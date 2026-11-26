using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MiniMes.Application.Common;
using MiniMes.Contracts.Erp;

namespace MiniMes.Application.Integration;

// Spec M8 2.4, rule I12: the ERP's answer to one of our messages. Accepted ends it (Acknowledged); Rejected puts it
// on the monitor with the ERP's code. An answer to a message we do not have is logged and dropped, never an error:
// throwing would requeue it forever.
public sealed record ApplyErpAckCommand(ErpEnvelope Envelope) : IRequest<InboundResult>;

public sealed class ApplyErpAckHandler(IAppDbContext db, TimeProvider time, ILogger<ApplyErpAckHandler> log)
    : IRequestHandler<ApplyErpAckCommand, InboundResult>
{
    public const string UnspecifiedCode = "UNSPECIFIED";

    public async Task<InboundResult> Handle(ApplyErpAckCommand cmd, CancellationToken ct)
    {
        ErpAck ack;
        try { ack = cmd.Envelope.ReadPayload<ErpAck>(); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new InboundResult(InboundOutcome.Unsupported, ErrorText: ex.Message);
        }
        if (ack.Result is not (ErpAckResults.Accepted or ErpAckResults.Rejected))
            return new InboundResult(InboundOutcome.Unsupported, ErrorText: $"Unknown result '{ack.Result}'.");

        var message = await db.OutboxMessages.SingleOrDefaultAsync(m => m.MessageId == ack.OriginalMessageId, ct);
        if (message is null)
        {
            log.LogWarning("ERP answered {Result} to message {MessageId}, which the MES never sent", ack.Result, ack.OriginalMessageId);
            return new InboundResult(InboundOutcome.AnswerIgnored);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var changed = ack.Result == ErpAckResults.Accepted
            ? message.Acknowledge(now)
            : message.Reject(string.IsNullOrWhiteSpace(ack.Code) ? UnspecifiedCode : ack.Code, ack.Text, now);
        if (!changed)
        {
            log.LogInformation("ERP answer {Result} to {MessageId} changes nothing: the message is already {Status}",
                ack.Result, ack.OriginalMessageId, message.Status);
            return new InboundResult(InboundOutcome.AnswerIgnored);
        }

        await db.SaveChangesAsync(ct);   // stale RowVersion (the dispatcher saving Sent) -> 409 -> the delivery is retried
        if (ack.Result == ErpAckResults.Accepted)
            log.LogInformation("ERP booked {MessageType} {MessageId} of {WoNo}", message.MessageType, message.MessageId, message.AggregateKey);
        else
            log.LogWarning("ERP rejected {MessageType} {MessageId} of {WoNo}: {Code} {Text}",
                message.MessageType, message.MessageId, message.AggregateKey, message.AckCode, message.AckText);
        return new InboundResult(InboundOutcome.AnswerApplied);
    }
}
