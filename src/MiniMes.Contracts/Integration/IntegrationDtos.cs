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
