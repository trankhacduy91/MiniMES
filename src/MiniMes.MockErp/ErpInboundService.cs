using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MiniMes.Contracts.Erp;
using MiniMes.MockErp.RabbitMq;
using MiniMes.MockErp.Store;

namespace MiniMes.MockErp;

// Start-up (books, broker) and the consumer of erp.mes-in: what the MES sends to the ERP.
public sealed class ErpInboundService(ErpStore store, RabbitMqBus bus, ErpMessageHandler handler) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await store.InitializeAsync(stoppingToken);
        await bus.ConnectAsync(stoppingToken);
        await bus.StartConsumingAsync(handler.HandleAsync, stoppingToken);
    }
}

// One delivery from the broker. Returns true = ack it, false = drop it (unreadable, or not for the ERP).
public sealed class ErpMessageHandler(ErpProcessor processor, IErpPublisher publisher, ILogger<ErpMessageHandler> log)
{
    // The answer is published BEFORE the delivery is acked: if the program dies in between, the broker redelivers,
    // the message is found already booked and the Accepted answer goes again.
    // (Ack first, answer second would lose the answer for good in that case.)
    public async Task<bool> HandleAsync(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var message = ErpProcessor.TryRead(body.Span, out var error);
        if (message is null)
        {
            log.LogError("Dropped a message that is not an ERP envelope: {Error}", error);
            return false;
        }

        ErpEnvelope? answer;
        try { answer = await processor.HandleAsync(message, ct); }
        catch (NotSupportedException ex)
        {
            log.LogError("Dropped {MessageType} {MessageId}: {Error}", message.MessageType, message.MessageId, ex.Message);
            return false;
        }
        if (answer is not null) await publisher.PublishAsync(answer, ErpTopology.AckRoutingKey, ct);
        return true;
    }
}
