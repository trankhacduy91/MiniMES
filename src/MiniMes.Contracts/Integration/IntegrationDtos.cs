namespace MiniMes.Contracts.Integration;

// Spec M8 2.6: the health bar of the Interface Monitor. Failed/Rejected count only what still needs a person
// (not resolved by hand). BrokerConnected is null when the interface is off.
public sealed record IntegrationHealthDto(
    bool Enabled,
    bool? BrokerConnected,
    int OutboxPending,
    int OutboxFailed,
    int OutboxRejected,
    int InboxFailed,
    DateTime? OldestPendingCreatedAt,   // UTC
    int? OldestPendingMinutes,
    bool PendingAlert);                 // the oldest Pending is older than Erp:PendingAlertMinutes (rule I13)

// Spec M8 2.6: one row of the Inbound tab (what the ERP sent). ErpOrderNo is read from the payload for the list.
public sealed record InboxMessageDto(
    Guid MessageId,
    string MessageType,
    string Source,
    string? ErpOrderNo,
    DateTime ReceivedAt,
    string Status,                 // Processed | Failed
    string? ErrorCode,
    string? ErrorText,
    int Attempts,
    DateTime? ProcessedAt,
    string? ResultRef,             // the WoNo it made or cancelled
    bool IsResolved,
    string? LastManualAction,
    string? LastManualBy,
    string? LastManualReason,
    DateTime? LastManualAt);

// One row of the Outbound tab (what the MES sends). AggregateKey = WoNo (ERP order number for an ErpAck).
public sealed record OutboxMessageDto(
    long Id,
    Guid MessageId,
    string MessageType,
    string AggregateKey,
    DateTime CreatedAt,
    string Status,                 // Pending | Sent | Acknowledged | Rejected | Failed
    int Attempts,
    DateTime NextAttemptAt,
    string? LastError,
    DateTime? SentAt,
    DateTime? AckAt,
    string? AckCode,
    string? AckText,
    bool IsResolved,
    bool NeedsAttention,
    string? LastManualAction,
    string? LastManualBy,
    string? LastManualReason,
    DateTime? LastManualAt);

// The payload of one message, pretty-printed, for the right-hand panel.
public sealed record InterfaceMessagePayloadDto(Guid MessageId, string Direction, string MessageType, string PayloadJson);

// Reprocess / Resend / Resolve: always with a reason (rule I14).
public sealed record InterfaceActionRequest(string? Reason);

// A WO from the ERP, Completed (or Closed), whose confirmation the ERP has not accepted (yet): the two systems
// disagree. ConfirmationStatus = "Missing" when there is no confirmation at all (completed while the interface was off).
public sealed record ReconciliationRowDto(
    string WoNo,
    string ErpOrderNo,
    string WoStatus,
    DateTime? CompletedAt,
    int QtyGood,
    string ConfirmationStatus,
    string? AckCode,
    string GoodsIssueStatus);

public static class InterfaceMonitorFilters
{
    public const string All = "All";
    public const string NeedsAttention = "NeedsAttention";   // Failed / Rejected and not resolved by hand
    public const int MaxRows = 200;
}
