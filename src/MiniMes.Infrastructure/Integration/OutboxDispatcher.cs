using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MiniMes.Application.Integration;
using MiniMes.Contracts.Erp;
using RabbitMQ.Client;

namespace MiniMes.Infrastructure.Integration;

// Spec M8 2.1: publish to mes.out with publisher confirms. One channel, one publish at a time (a channel is not for
// two threads). mandatory: a message no queue takes is an error, not a silent drop.
public sealed class RabbitMqErpPublisher(RabbitMqConnection rabbit) : IErpPublisher, IAsyncDisposable
{
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChannel? _channel;

    public async Task PublishAsync(ErpEnvelope message, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_channel is not { IsOpen: true })
            {
                var connection = rabbit.Current ?? throw new InvalidOperationException("Not connected to RabbitMQ yet.");
                if (_channel is not null) await _channel.DisposeAsync();
                _channel = null;
                _channel = await connection.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
            }
            var props = new BasicProperties
            {
                MessageId = message.MessageId.ToString(),
                Type = message.MessageType,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent,
            };
            // A broker that accepts the socket but never confirms must not freeze the dispatcher.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConfirmTimeout);
            try
            {
                await _channel.BasicPublishAsync(ErpTopology.MesExchange, ErpTopology.ErpRoutingKey, mandatory: true, props,
                    JsonSerializer.SerializeToUtf8Bytes(message, ErpJson.Options), timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"RabbitMQ did not confirm within {ConfirmTimeout.TotalSeconds:0} s.");
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null) await _channel.DisposeAsync();
        _gate.Dispose();
    }
}

// The timer around OutboxDispatchService: every Erp:DispatchIntervalSeconds, one pass in its own DI scope.
public sealed class OutboxDispatcher(IServiceScopeFactory scopes, IOptions<ErpOptions> options, TimeProvider time,
    ILogger<OutboxDispatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.DispatchIntervalSeconds)), time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<OutboxDispatchService>();
                    // A full batch means more may be due: go on at once instead of waiting a tick per 20 rows.
                    while ((await service.DispatchDueAsync(stoppingToken)) is { } r && r.Sent + r.Failed == OutboxDispatchService.BatchSize) { }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Outbox pass failed; the next tick tries again");   // e.g. the database is down
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}

// Erp:Enabled = false: the health query still answers, with no broker.
public sealed class NoErpBroker : IErpBrokerStatus
{
    public bool? IsConnected => null;
}
