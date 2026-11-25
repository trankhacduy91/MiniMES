using MiniMes.Domain.Common;

namespace MiniMes.Domain.Integration;

public enum OutboxStatus { Pending, Sent, Acknowledged, Rejected, Failed }

// Spec M8 2.3-2.4: a message for the ERP, written in the same transaction as the business change that causes it
// (WO Completed), sent later by the dispatcher. Two different "done"s (rule I12): Sent = the broker has it,
// Acknowledged = the ERP booked it. Only Acknowledged is the end.
//
//   Pending --publish ok--> Sent --ERP Accepted--> Acknowledged          (Accepted is final)
//      |                      '---ERP Rejected--> Rejected --Resend--> Pending
//      '--MaxAttempts failed tries--> Failed --Resend--> Pending
//   Failed | Rejected --Resolve(reason)--> same status, ResolvedAt set   (handled outside, e.g. booked by hand in ERP)
//
// The ERP's answer may overtake the dispatcher: the broker took the message, the ERP booked it and answered before
// the dispatcher saved Sent. So the ERP may answer a Pending message, and MarkSent on an answered one changes nothing.
// Not IAudited (the dispatcher updates rows every few seconds); only the manual columns are (rule I14).
public class OutboxMessage : IAuditedColumns
{
    public const int MessageTypeMaxLength = 50;
    public const int AggregateKeyMaxLength = 50;
    public const int ErrorMaxLength = 2000;
    public const int AckCodeMaxLength = 50;
    public const int AckTextMaxLength = 2000;

    public long Id { get; private set; }                 // identity: the sending order (rule I11)
    public Guid MessageId { get; private set; }          // the same for every try and every resend (rule I1)
    public string MessageType { get; private set; }
    public string AggregateKey { get; private set; }     // WoNo (or ErpOrderNo for an answer to an order)
    public string PayloadJson { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public OutboxStatus Status { get; private set; } = OutboxStatus.Pending;
    public int Attempts { get; private set; }            // failed tries since creation or the last resend
    public DateTime NextAttemptAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTime? SentAt { get; private set; }
    public DateTime? AckAt { get; private set; }
    public string? AckCode { get; private set; }
    public string? AckText { get; private set; }
    [AuditedColumn] public ManualAction? LastManualAction { get; private set; }
    [AuditedColumn] public string? LastManualBy { get; private set; }
    [AuditedColumn] public string? LastManualReason { get; private set; }
    [AuditedColumn] public DateTime? LastManualAt { get; private set; }
    public DateTime? ResolvedAt { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    private OutboxMessage() { MessageType = AggregateKey = PayloadJson = string.Empty; }

    public static OutboxMessage Create(string messageType, string aggregateKey, string payloadJson, DateTime nowUtc,
        Guid? messageId = null)
    {
        var id = messageId ?? Guid.NewGuid();
        if (id == Guid.Empty) throw new DomainException("MessageId is required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);
        return new OutboxMessage
        {
            MessageId = id,
            MessageType = Messages.Required(messageType, MessageTypeMaxLength, "MessageType"),
            AggregateKey = Messages.Required(aggregateKey, AggregateKeyMaxLength, "AggregateKey"),
            PayloadJson = payloadJson,
            CreatedAt = nowUtc,
            NextAttemptAt = nowUtc,   // send at the next dispatcher tick
        };
    }

    public bool IsResolved => ResolvedAt is not null;

    // Needs a person: given up after MaxAttempts, or refused by the ERP, and not handled by hand yet.
    public bool NeedsAttention => (Status is OutboxStatus.Failed or OutboxStatus.Rejected) && !IsResolved;

    public void MarkSent(DateTime nowUtc)
    {
        if (Status is OutboxStatus.Acknowledged or OutboxStatus.Rejected) return;   // the ERP answered first
        if (Status != OutboxStatus.Pending) throw new DomainException($"Outbox message {MessageId} is {Status}; it is not waiting to be sent.");
        Status = OutboxStatus.Sent;
        SentAt = nowUtc;
        LastError = null;
    }

    // One failed publish. retryDelay comes from RetryBackoff.Next(Attempts + 1, jitter).
    public void RecordFailedAttempt(string error, DateTime nowUtc, int maxAttempts, TimeSpan retryDelay)
    {
        if (Status != OutboxStatus.Pending) throw new DomainException($"Outbox message {MessageId} is {Status}; it is not waiting to be sent.");
        if (maxAttempts < 1) throw new DomainException("MaxAttempts must be at least 1.");
        if (retryDelay < TimeSpan.Zero) throw new DomainException("Retry delay cannot be negative.");

        Attempts++;
        LastError = Messages.Truncate(string.IsNullOrWhiteSpace(error) ? "Unknown error" : error, ErrorMaxLength);
        if (Attempts >= maxAttempts) Status = OutboxStatus.Failed;   // rule I13: stop and wait for a person
        else NextAttemptAt = nowUtc + retryDelay;
    }

    // ERP Accepted. Final: a later or repeated answer never changes it. False = nothing changed (log it, no error).
    public bool Acknowledge(DateTime nowUtc)
    {
        if (Status == OutboxStatus.Acknowledged) return false;
        Status = OutboxStatus.Acknowledged;
        AckAt = nowUtc;
        AckCode = AckText = null;
        LastError = null;
        return true;
    }

    // ERP Rejected. Ignored after an Accepted (an old answer arriving late must not undo a booking).
    public bool Reject(string code, string? text, DateTime nowUtc)
    {
        if (Status == OutboxStatus.Acknowledged) return false;
        AckCode = Messages.Required(code, AckCodeMaxLength, "Rejection code");
        AckText = text is null ? null : Messages.Truncate(text, AckTextMaxLength);
        Status = OutboxStatus.Rejected;
        AckAt = nowUtc;
        return true;
    }

    // Send again with the same MessageId (the ERP records only accepted ids, so it processes it again).
    public void Resend(string by, string reason, DateTime nowUtc)
    {
        EnsureNeedsAttention("resent");
        SetManual(ManualAction.Resend, by, reason, nowUtc);
        Status = OutboxStatus.Pending;
        Attempts = 0;
        NextAttemptAt = nowUtc;
        LastError = null;
        AckAt = null;
        AckCode = AckText = null;
    }

    public void Resolve(string by, string reason, DateTime nowUtc)
    {
        EnsureNeedsAttention("resolved");
        SetManual(ManualAction.Resolve, by, reason, nowUtc);
        ResolvedAt = nowUtc;
    }

    private void EnsureNeedsAttention(string verb)
    {
        if (Status is not (OutboxStatus.Failed or OutboxStatus.Rejected))
            throw new DomainException($"Outbox message {MessageId} is {Status}; only a Failed or Rejected message can be {verb}.");
        if (IsResolved) throw new DomainException($"Outbox message {MessageId} was resolved by hand; it cannot be {verb}.");
    }

    private void SetManual(ManualAction action, string by, string reason, DateTime nowUtc)
    {
        var who = Messages.Required(by, Messages.ByMaxLength, "User");
        var why = Messages.Required(reason, Messages.ReasonMaxLength, "Reason");
        (LastManualAction, LastManualBy, LastManualReason, LastManualAt) = (action, who, why, nowUtc);
    }
}
