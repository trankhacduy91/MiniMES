using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MiniMes.Application.Integration;
using MiniMes.Contracts.Erp;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MiniMes.Infrastructure.Integration;

public enum DeliveryAction
{
    Ack,          // done (created, cancelled, duplicate, or refused and stored): the broker may forget it
    DeadLetter,   // unreadable or not for the MES: nack without requeue -> mes.erp-in.dlq
    Requeue,      // technical failure after the in-process retries: back to the queue, delivered again later
}

// Spec M8 2.2, the table "kết quả → hành động với broker". No RabbitMQ type here, so the integration tests drive it
// without a broker (step 4); the consumer below only turns the answer into ack/nack.
public sealed class ErpDeliveryHandler(IServiceScopeFactory scopes, TimeProvider time, ILogger<ErpDeliveryHandler> log)
{
    // Short in-process retries for a deadlock or a timeout; longer outages go back to the broker (Requeue).
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    public async Task<DeliveryAction> HandleAsync(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var envelope = ErpEnvelope.TryParse(body.Span, out var error);
        if (envelope is null)
        {
            log.LogError("Dead-lettered a message from the ERP that is not an envelope: {Error}", error);
            return DeliveryAction.DeadLetter;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // A scope per try: a failed SaveChanges leaves the DbContext dirty, the next try starts clean.
                using var scope = scopes.CreateScope();
                // The ERP's answers (mes.erp-ack) and its orders (mes.erp-in) share this path; the type decides.
                IRequest<InboundResult> command = envelope.MessageType == ErpMessageTypes.ErpAck
                    ? new ApplyErpAckCommand(envelope)
                    : new ReceiveErpMessageCommand(envelope);
                var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(command, ct);
                return result.Outcome == InboundOutcome.Unsupported ? DeliveryAction.DeadLetter : DeliveryAction.Ack;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (attempt >= RetryDelays.Count)
                {
                    log.LogError(ex, "ERP message {MessageId} ({MessageType}) failed {Tries} times: back to the queue",
                        envelope.MessageId, envelope.MessageType, attempt + 1);
                    return DeliveryAction.Requeue;
                }
                log.LogWarning("ERP message {MessageId} failed ({Error}); retry in {Delay}", envelope.MessageId, ex.Message, RetryDelays[attempt]);
                await Task.Delay(RetryDelays[attempt], time, ct);
            }
        }
    }
}

// The consumer of mes.erp-in (orders) and mes.erp-ack (answers), on one channel. Manual ack AFTER the database commit (inside the handler): a crash in between makes
// the broker deliver again, and the inbox turns that into a Duplicate. Prefetch 10: never pull the whole queue
// into memory. Deliveries are handled one at a time (the client's default dispatch concurrency is 1).
public sealed class ErpInboundConsumer(RabbitMqConnection rabbit, ErpDeliveryHandler handler, ILogger<ErpInboundConsumer> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IChannel channel;
        try
        {
            var connection = await rabbit.GetAsync(stoppingToken);
            channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
            await RabbitMqConnection.DeclareTopologyAsync(channel, stoppingToken);
            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 10, global: false, stoppingToken);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            // Wrong password or settings: the API keeps serving the plant; the interface is off and says why.
            log.LogError(ex, "ERP interface not started");
            return;
        }

        await using (channel)
        {
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += async (_, ea) =>
            {
                var action = await handler.HandleAsync(ea.Body, stoppingToken);
                if (action == DeliveryAction.Ack)
                    await channel.BasicAckAsync(ea.DeliveryTag, multiple: false, stoppingToken);
                else
                    await channel.BasicNackAsync(ea.DeliveryTag, multiple: false, requeue: action == DeliveryAction.Requeue, stoppingToken);
            };
            await channel.BasicConsumeAsync(ErpTopology.MesInboundQueue, autoAck: false, consumer, stoppingToken);
            await channel.BasicConsumeAsync(ErpTopology.MesAckQueue, autoAck: false, consumer, stoppingToken);
            log.LogInformation("Consuming ERP orders from {Queue} and answers from {AckQueue}", ErpTopology.MesInboundQueue, ErpTopology.MesAckQueue);
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            catch (OperationCanceledException) { }
        }
    }
}
