using System.Text.Json;
using Microsoft.Extensions.Logging;
using MiniMes.Contracts.Erp;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace MiniMes.MockErp.RabbitMq;

public sealed class RabbitMqSettings
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string VirtualHost { get; set; } = "/";
    public string UserName { get; set; } = "minimes";
    public string Password { get; set; } = "";
}

// The mock ERP's side of the broker (RabbitMQ.Client 7.x, async API). One connection; one channel to publish with
// publisher confirms, one channel to consume (a channel must not be used by two threads at once).
// The client's automatic recovery reconnects after a broker restart and re-registers the consumer.
public sealed class RabbitMqBus(RabbitMqSettings settings, ILogger<RabbitMqBus> log) : IErpPublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private IConnection? _connection;
    private IChannel? _publishChannel;
    private IChannel? _consumeChannel;

    // Waits for the broker (it may start after us in docker compose), then declares the whole topology.
    public async Task ConnectAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            HostName = settings.Host, Port = settings.Port, VirtualHost = settings.VirtualHost,
            UserName = settings.UserName, Password = settings.Password,
            ClientProvidedName = "MockErp",          // shows in the management UI's Connections tab
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
        };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _connection = await factory.CreateConnectionAsync(ct);
                break;
            }
            catch (BrokerUnreachableException ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("RabbitMQ {Host}:{Port} not reachable (try {Attempt}): {Error}. Retrying in 5 s",
                    settings.Host, settings.Port, attempt, ex.InnerException?.Message ?? ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }

        // Tracking on: BasicPublishAsync returns only once the broker has the message, and throws if it refuses it
        // or if no queue took it (mandatory).
        _publishChannel = await _connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        _consumeChannel = await _connection.CreateChannelAsync(cancellationToken: ct);
        await DeclareTopologyAsync(_consumeChannel, ct);
        log.LogInformation("Connected to RabbitMQ {Host}:{Port}", settings.Host, settings.Port);
    }

    public static async Task DeclareTopologyAsync(IChannel ch, CancellationToken ct)
    {
        foreach (var exchange in ErpTopology.Exchanges)
            await ch.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
        foreach (var (queue, exchange, routingKey, arguments) in ErpTopology.Bindings)
        {
            await ch.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: arguments, cancellationToken: ct);
            await ch.QueueBindAsync(queue, exchange, routingKey, cancellationToken: ct);
        }
    }

    public async Task PublishAsync(ErpEnvelope message, string routingKey, CancellationToken ct)
    {
        var channel = _publishChannel ?? throw new InvalidOperationException("Not connected to RabbitMQ yet.");
        var props = new BasicProperties
        {
            MessageId = message.MessageId.ToString(),
            Type = message.MessageType,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,   // written to disk: survives a broker restart
            Timestamp = new AmqpTimestamp(new DateTimeOffset(message.OccurredAtUtc).ToUnixTimeSeconds()),
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(message, ErpJson.Options);
        await _publishLock.WaitAsync(ct);
        try
        {
            await channel.BasicPublishAsync(ErpTopology.ErpExchange, routingKey, mandatory: true, props, body, ct);
        }
        finally { _publishLock.Release(); }
    }

    // Manual ack, after the handler returned: a crash in between means the broker delivers the message again.
    public async Task StartConsumingAsync(Func<ReadOnlyMemory<byte>, CancellationToken, Task<bool>> handle, CancellationToken ct)
    {
        var channel = _consumeChannel ?? throw new InvalidOperationException("Not connected to RabbitMQ yet.");
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 10, global: false, ct);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            bool ack;
            try { ack = await handle(ea.Body, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Handling message {MessageId} failed; it goes back to the queue", ea.BasicProperties.MessageId);
                await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: true, ct);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);   // do not spin on a message that keeps failing
                return;
            }
            if (ack) await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, ct);
            else await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: false, ct);   // unreadable: drop
        };
        await channel.BasicConsumeAsync(ErpTopology.ErpInboundQueue, autoAck: false, consumer, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_consumeChannel is not null) await _consumeChannel.DisposeAsync();
        if (_publishChannel is not null) await _publishChannel.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
        _publishLock.Dispose();
    }
}
