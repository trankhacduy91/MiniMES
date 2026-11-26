extern alias mockerp;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MiniMes.Application.Integration;
using MiniMes.Contracts.Auth;
using MiniMes.Contracts.Erp;
using MiniMes.Infrastructure.Persistence;
using MiniMes.IntegrationTests.Infrastructure;
using Testcontainers.RabbitMq;
using ErpMessageHandler = mockerp::MiniMes.MockErp.ErpMessageHandler;
using ErpOrders = mockerp::MiniMes.MockErp.ErpOrders;
using ErpProcessor = mockerp::MiniMes.MockErp.ErpProcessor;
using ErpStore = mockerp::MiniMes.MockErp.Store.ErpStore;
using RabbitMqBus = mockerp::MiniMes.MockErp.RabbitMq.RabbitMqBus;
using RabbitMqSettings = mockerp::MiniMes.MockErp.RabbitMq.RabbitMqSettings;

namespace MiniMes.IntegrationTests.Erp;

// Spec M8 step 7: the whole interface, over a real RabbitMQ.
//   MockErp (its real books, processor and bus, in this process)  <->  RabbitMQ container  <->  the API with the
//   ERP interface on (consumer + outbox dispatcher), on its own SQL Server container.
// Fixed host port for the broker, chosen free at start: the outage test stops and starts the container, and both
// sides must find it again at the same address (as MosquittoFixture does for M4).
public sealed class ErpFixture : IAsyncLifetime
{
    public const string UserName = "minimes";
    public const string Password = "erp-test-Pass1";

    private readonly SqlServerFixture _sql = new();
    private readonly RabbitMqContainer _broker;
    private readonly string _books = Path.Combine(Path.GetTempPath(), $"mockerp-e2e-{Guid.NewGuid():N}.db");
    private readonly CancellationTokenSource _stop = new();
    private RabbitMqBus _erpBus = default!;

    public ErpFixture()
    {
        Port = FreePort();
        _broker = new RabbitMqBuilder("rabbitmq:4-management")   // same image as docker-compose
            .WithUsername(UserName).WithPassword(Password)
            .WithPortBinding(Port, 5672)
            .Build();
    }

    public int Port { get; }
    public ApiFactory Factory { get; private set; } = default!;
    public ErpStore Books { get; private set; } = default!;
    public ErpOrders Orders { get; private set; } = default!;

    // How many times each MES message reached the ERP: "booked once" means more when it arrived twice.
    public ConcurrentDictionary<Guid, int> Deliveries { get; } = new();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_sql.InitializeAsync(), _broker.StartAsync());

        Factory = new ApiFactory(_sql, erp: new ErpBroker(Port, UserName, Password));
        var status = Factory.Services.GetRequiredService<IErpBrokerStatus>();   // starts the host: consumer + dispatcher
        await WaitUntilAsync(() => status.IsConnected == true, TimeSpan.FromSeconds(30), "the API connected to RabbitMQ");
        await Task.Delay(500);   // the consumer declares the topology right after connecting

        Books = ErpStore.ForFile(_books);
        await Books.InitializeAsync();
        _erpBus = new RabbitMqBus(new RabbitMqSettings { Host = "localhost", Port = Port, UserName = UserName, Password = Password },
            NullLogger<RabbitMqBus>.Instance);
        await _erpBus.ConnectAsync(_stop.Token);
        var processor = new ErpProcessor(Books, TimeProvider.System, NullLogger<ErpProcessor>.Instance);
        var handler = new ErpMessageHandler(processor, _erpBus, NullLogger<ErpMessageHandler>.Instance);
        Orders = new ErpOrders(Books, _erpBus, TimeProvider.System);
        await _erpBus.StartConsumingAsync(async (body, ct) =>
        {
            if (ErpEnvelope.TryParse(body.Span, out _) is { } e) Deliveries.AddOrUpdate(e.MessageId, 1, (_, n) => n + 1);
            return await handler.HandleAsync(body, ct);
        }, _stop.Token);
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await _erpBus.DisposeAsync();
        await Factory.DisposeAsync();
        await _broker.DisposeAsync();
        await _sql.DisposeAsync();
        foreach (var f in new[] { _books, _books + "-wal", _books + "-shm" })
            try { File.Delete(f); } catch (IOException) { }
    }

    // "docker compose stop rabbitmq" of a maintenance window, inside a test.
    public Task StopBrokerAsync() => _broker.StopAsync();

    public Task StartBrokerAsync() => _broker.StartAsync();

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = Factory.Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task<HttpClient> LoginAsync(string employeeCode)
    {
        var client = Factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(employeeCode, ApiFixture.DemoPassword));
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<LoginResponse>())!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public static async Task<T> WaitForAsync<T>(Func<Task<T>> read, Func<T, bool> done, TimeSpan timeout, string what)
    {
        var until = DateTime.UtcNow + timeout;
        var value = await read();
        while (!done(value))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Waited {timeout.TotalSeconds:0} s for {what}; last value: {value}");
            await Task.Delay(200);
            value = await read();
        }
        return value;
    }

    private static async Task WaitUntilAsync(Func<bool> done, TimeSpan timeout, string what)
        => await WaitForAsync(() => Task.FromResult(done()), d => d, timeout, what);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

// Process-wide environment variables configure each API host (see ApiFactory): this collection must build its host
// alone, like the Mqtt one.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ErpCollection : ICollectionFixture<ErpFixture>
{
    public const string Name = "Erp";
}
