using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MediatR;
using MiniMes.Infrastructure.Integration;
using MiniMes.Application.Integration;
using MiniMes.Application.Planning;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using MiniMes.Application.Execution;
using MiniMes.Application.Labels;
using MiniMes.Application.Material;
using MiniMes.Application.Oee;
using MiniMes.Infrastructure.Persistence;

namespace MiniMes.IntegrationTests.Infrastructure;

// Runs the real API in memory against the container DB. With mqttPort (M4 step 9) the MQTT ingest and its
// background services run too, against the test broker on localhost.
// M8 step 7: with erp, the ERP interface runs too (consumer + outbox dispatcher) against the test RabbitMQ.
public sealed record ErpBroker(int Port, string UserName, string Password);

public sealed class ApiFactory(SqlServerFixture sql, int? mqttPort = null, ErpBroker? erp = null) : WebApplicationFactory<Program>
{
    public const string JwtKey = "integration-test-key-at-least-32-chars!";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Testing does not read user-secrets, so secrets come from environment variables
        // (same mechanism as CI). Set before the host is built, i.e. before Program.cs reads config.
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", sql.ConnectionString);
        Environment.SetEnvironmentVariable("Jwt__Key", JwtKey);
        Environment.SetEnvironmentVariable("Mqtt__Enabled", mqttPort is null ? "false" : "true"); // no broker: ingest off
        Environment.SetEnvironmentVariable("Oee__SnapshotJobEnabled", "false");   // M5: tests drive the snapshot service themselves
        Environment.SetEnvironmentVariable("Spc__SamplerEnabled", "false");       // M7: tests drive the SPC sampler themselves
        Environment.SetEnvironmentVariable("Mqtt__Host", "localhost");
        Environment.SetEnvironmentVariable("Mqtt__Port", (mqttPort ?? 1883).ToString(System.Globalization.CultureInfo.InvariantCulture));
        // M8: process-wide too, so every factory sets it, on or off (an "on" left by the ERP host must not leak).
        Environment.SetEnvironmentVariable("Erp__Enabled", erp is null ? "false" : "true");
        Environment.SetEnvironmentVariable("Erp__RabbitMq__Host", "localhost");
        Environment.SetEnvironmentVariable("Erp__RabbitMq__Port", (erp?.Port ?? 5672).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable("Erp__RabbitMq__UserName", erp?.UserName ?? "minimes");
        Environment.SetEnvironmentVariable("Erp__RabbitMq__Password", erp?.Password ?? "");
        Environment.SetEnvironmentVariable("Erp__DispatchIntervalSeconds", "1");
        builder.UseEnvironment("Testing"); // Program.cs: Testing -> MigrateAsync + seed
        // Tests never call the public Labelary service: a fake records the ZPL and returns a tiny PNG.
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILabelPreview>(LabelPreview);
            // Added to the interceptors of the real configuration (EF Core 8+), production wiring unchanged.
            services.ConfigureDbContext<AppDbContext>(o => o.AddInterceptors(ScanGate, QueryBarrier));
            // M5: the MQTT host announces stops of 5 s or more, so its test does not wait a real minute.
            if (mqttPort is not null) services.Configure<OeeOptions>(o => o.MicroStopThresholdSec = 5);
            // M6: the M3-M5 tests scan boards without loading reels, the case the flag exists for. Consumption
            // tests switch it on for themselves (MaterialEnforcement).
            services.Configure<MaterialOptions>(o => o.EnforceLoadedMaterial = false);
            // M6 step 5 (g): a second consumption handler, after the real one, that can be made to fail.
            services.AddSingleton(ConsumptionFault);
            services.AddTransient<INotificationHandler<SerialScannedOk>, ConsumptionFaultHandler>();
            // M8 step 5: a second WorkOrderCompleted handler, after the outbox one, that can be made to fail.
            services.AddSingleton(CompletionFault);
            services.AddTransient<INotificationHandler<WorkOrderCompleted>, CompletionFaultHandler>();
            // M8 step 7 (c): the real publisher, wrapped so a test can make it "crash" right after the broker took a message.
            if (erp is not null)
            {
                services.AddSingleton<RabbitMqErpPublisher>();
                services.AddSingleton<IErpPublisher>(sp => new CrashAfterPublish(sp.GetRequiredService<RabbitMqErpPublisher>(), PublishFault));
            }
        });
    }

    public FakeLabelPreview LabelPreview { get; } = new();

    // Replays scan races in a fixed order (see ScanGate).
    public ScanGate ScanGate { get; } = new();

    // Forces check-then-insert races (M7 alert dedupe, see QueryBarrier).
    public QueryBarrier QueryBarrier { get; } = new();

    public ConsumptionFault ConsumptionFault { get; } = new();

    public CompletionFault CompletionFault { get; } = new();

    public PublishFault PublishFault { get; } = new();
}

// The dispatcher dies between "the broker confirmed" and "Sent is saved": the row stays Pending and goes again.
public sealed class PublishFault
{
    private int _crashes;
    public void CrashAfterNextPublishes(int count) => Interlocked.Exchange(ref _crashes, count);
    public bool TakeCrash() => Interlocked.Decrement(ref _crashes) >= 0;
}

public sealed class CrashAfterPublish(IErpPublisher inner, PublishFault fault) : IErpPublisher
{
    public async Task PublishAsync(MiniMes.Contracts.Erp.ErpEnvelope message, CancellationToken ct)
    {
        await inner.PublishAsync(message, ct);   // the broker has it now
        if (fault.TakeCrash()) throw new IOException("Simulated crash after the broker confirmed the message.");
    }
}

// Makes the completion of one work order throw after the ERP outbox rows were added (M8 rule I8).
public sealed class CompletionFault
{
    public volatile int FailForWoId;
}

public sealed class CompletionFaultHandler(CompletionFault fault) : INotificationHandler<WorkOrderCompleted>
{
    public Task Handle(WorkOrderCompleted e, CancellationToken ct)
        => e.WoId == fault.FailForWoId ? throw new InvalidOperationException("Injected completion failure.") : Task.CompletedTask;
}

// Makes the consumption of one serial throw, to prove the scan rolls back with it (M6 2.5).
public sealed class ConsumptionFault
{
    public volatile string? FailForSerialNo;
}

public sealed class ConsumptionFaultHandler(ConsumptionFault fault) : INotificationHandler<SerialScannedOk>
{
    public Task Handle(SerialScannedOk e, CancellationToken ct)
        => e.SerialNo == fault.FailForSerialNo ? throw new InvalidOperationException("Injected consumption failure.") : Task.CompletedTask;
}

public sealed class FakeLabelPreview : ILabelPreview
{
    public static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    public string? LastZpl { get; private set; }
    public string? LastInches { get; private set; }

    public Task<byte[]> RenderPngAsync(string zpl, string labelaryInches, CancellationToken ct)
    {
        LastZpl = zpl;
        LastInches = labelaryInches;
        return Task.FromResult(Png);
    }
}
