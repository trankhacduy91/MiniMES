using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MiniMes.Application.Integration;
using MiniMes.Contracts.Erp;
using MiniMes.Domain.Integration;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace MiniMes.Infrastructure.Integration;

// Spec M8 bước 4: the MES's one connection to RabbitMQ, shared by the consumers and (step 6) the dispatcher.
// The first connect waits for the broker with the outbox's own backoff (5 s, 10 s ... 10 min, jitter): the API
// starts and serves the plant while the broker is down, the ERP interface simply joins later. After that, the
// client's automatic recovery reconnects and re-registers consumers on its own.
public sealed class RabbitMqConnection(IOptions<ErpOptions> options, TimeProvider time, ILogger<RabbitMqConnection> log)
    : IErpBrokerStatus, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;

    public bool IsOpen => _connection?.IsOpen == true;

    bool? IErpBrokerStatus.IsConnected => IsOpen;

    // The connection if the first connect is done (it may be recovering: IsOpen false). Never waits: the dispatcher
    // must record a failed try while the broker is away, not hang in the connect loop.
    public IConnection? Current => _connection;

    public async Task<IConnection> GetAsync(CancellationToken ct)
    {
        if (_connection is not null) return _connection;
        await _gate.WaitAsync(ct);
        try
        {
            return _connection ??= await ConnectAsync(ct);
        }
        finally { _gate.Release(); }
    }

    private async Task<IConnection> ConnectAsync(CancellationToken ct)
    {
        var o = options.Value.RabbitMq;
        if (string.IsNullOrEmpty(o.Password))
            throw new InvalidOperationException("Erp:RabbitMq:Password is not set (user-secrets in Development, Erp__RabbitMq__Password elsewhere).");
        var factory = new ConnectionFactory
        {
            HostName = o.Host, Port = o.Port, VirtualHost = o.VirtualHost, UserName = o.UserName, Password = o.Password,
            ClientProvidedName = "MiniMes.Api",
            AutomaticRecoveryEnabled = true,
            TopologyRecoveryEnabled = true,
        };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var connection = await factory.CreateConnectionAsync(ct);
                log.LogInformation("ERP interface connected to RabbitMQ {Host}:{Port}", o.Host, o.Port);
                return connection;
            }
            catch (BrokerUnreachableException ex)
            {
                var delay = RetryBackoff.Next(attempt, (Random.Shared.NextDouble() * 2 - 1) * RetryBackoff.MaxJitter);
                log.LogWarning("RabbitMQ {Host}:{Port} not reachable (try {Attempt}): {Error}. Next try in {Delay}",
                    o.Host, o.Port, attempt, ex.InnerException?.Message ?? ex.Message, delay);
                await Task.Delay(delay, time, ct);
            }
        }
    }

    // Both programs declare everything (ErpTopology): a sender that starts first still finds its queue.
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

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
        _gate.Dispose();
    }
}
