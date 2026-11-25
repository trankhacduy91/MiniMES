using MiniMes.Domain.Common;

namespace MiniMes.Domain.Integration;

// Received is only seen inside the receiving transaction: every committed row is Processed or Failed.
public enum InboxStatus { Received, Processed, Failed }

// Spec M8 2.2: one row per message received from the ERP. MessageId is the primary key, so the same message
// delivered twice (broker redelivery, ERP resend) fails the insert and is skipped (rule I2): the database decides,
// not an "already exists?" query that two consumers could both pass.
// The payload is kept so a Failed message can be processed again after master data is fixed (rule I6), without
// asking the ERP to send it again. Not IAudited: only the manual columns are (rule I14), like MachineStateHistory.
public class InboxMessage : IAuditedColumns
{
    public const int MessageTypeMaxLength = 50;
    public const int SourceMaxLength = 50;
    public const int ErrorCodeMaxLength = 50;
    public const int ErrorTextMaxLength = 2000;
    public const int ResultRefMaxLength = 50;

    public Guid MessageId { get; private set; }
    public string MessageType { get; private set; }
    public int SchemaVersion { get; private set; }
    public string Source { get; private set; }
    public DateTime OccurredAt { get; private set; }     // at the sender
    public string PayloadJson { get; private set; }
    public DateTime ReceivedAt { get; private set; }     // first receipt; a reprocess does not change it
    public InboxStatus Status { get; private set; } = InboxStatus.Received;
    public int Attempts { get; private set; }            // 1 + number of reprocesses
    public string? ErrorCode { get; private set; }
    public string? ErrorText { get; private set; }
    public DateTime? ProcessedAt { get; private set; }
    public string? ResultRef { get; private set; }       // what it produced, e.g. the WoNo
    [AuditedColumn] public ManualAction? LastManualAction { get; private set; }
    [AuditedColumn] public string? LastManualBy { get; private set; }
    [AuditedColumn] public string? LastManualReason { get; private set; }
    [AuditedColumn] public DateTime? LastManualAt { get; private set; }   // always changes: every manual action gets audit rows
    public DateTime? ResolvedAt { get; private set; }    // handled outside the system; stays Failed for the record
    public byte[] RowVersion { get; private set; } = [];

    private InboxMessage() { MessageType = Source = PayloadJson = string.Empty; }

    public static InboxMessage Receive(Guid messageId, string messageType, int schemaVersion, string source,
        DateTime occurredAtUtc, string payloadJson, DateTime nowUtc)
    {
        if (messageId == Guid.Empty) throw new DomainException("MessageId is required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(messageType);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);
        if (messageType.Length > MessageTypeMaxLength) throw new DomainException($"MessageType must be at most {MessageTypeMaxLength} characters.");
        if (source.Length > SourceMaxLength) throw new DomainException($"Source must be at most {SourceMaxLength} characters.");

        return new InboxMessage
        {
            MessageId = messageId, MessageType = messageType, SchemaVersion = schemaVersion, Source = source,
            OccurredAt = occurredAtUtc, PayloadJson = payloadJson, ReceivedAt = nowUtc, Attempts = 1,
        };
    }

    public bool IsResolved => ResolvedAt is not null;

    public void Done(string? resultRef, DateTime nowUtc)
    {
        EnsureReceived();
        if (resultRef?.Length > ResultRefMaxLength) throw new DomainException($"ResultRef must be at most {ResultRefMaxLength} characters.");
        Status = InboxStatus.Processed;
        ResultRef = resultRef;
        ErrorCode = ErrorText = null;   // a reprocess that works clears the old error; the audit keeps who reprocessed
        ProcessedAt = nowUtc;
    }

    // A data error (rule I6): stored, not retried; a person fixes the cause and reprocesses.
    public void Fail(string errorCode, string errorText, DateTime nowUtc)
    {
        EnsureReceived();
        var code = Messages.Required(errorCode, ErrorCodeMaxLength, "Error code");
        var text = Messages.Truncate(Messages.Required(errorText, int.MaxValue, "Error text"), ErrorTextMaxLength);
        (ErrorCode, ErrorText) = (code, text);
        Status = InboxStatus.Failed;
        ProcessedAt = nowUtc;
    }

    // Back to Received, inside the reprocessing transaction, then Done or Fail again.
    public void Reprocess(string by, string reason, DateTime nowUtc)
    {
        if (Status != InboxStatus.Failed) throw new DomainException($"Message {MessageId} is {Status}; only a Failed message can be reprocessed.");
        if (IsResolved) throw new DomainException($"Message {MessageId} was resolved by hand; it cannot be reprocessed.");
        SetManual(ManualAction.Reprocess, by, reason, nowUtc);
        Attempts++;
        Status = InboxStatus.Received;
    }

    public void Resolve(string by, string reason, DateTime nowUtc)
    {
        if (Status != InboxStatus.Failed) throw new DomainException($"Message {MessageId} is {Status}; only a Failed message can be resolved.");
        if (IsResolved) throw new DomainException($"Message {MessageId} is already resolved.");
        SetManual(ManualAction.Resolve, by, reason, nowUtc);
        ResolvedAt = nowUtc;
    }

    private void SetManual(ManualAction action, string by, string reason, DateTime nowUtc)
    {
        // check both before changing anything: a refused call leaves the entity as it was
        var who = Messages.Required(by, Messages.ByMaxLength, "User");
        var why = Messages.Required(reason, Messages.ReasonMaxLength, "Reason");
        (LastManualAction, LastManualBy, LastManualReason, LastManualAt) = (action, who, why, nowUtc);
    }

    private void EnsureReceived()
    {
        if (Status != InboxStatus.Received)
            throw new DomainException($"Message {MessageId} is {Status}; it is not being processed.");
    }
}
