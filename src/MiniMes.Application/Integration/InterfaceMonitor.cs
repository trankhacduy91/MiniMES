using System.Text.Json;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using MiniMes.Application.Common;
using MiniMes.Contracts.Erp;
using MiniMes.Contracts.Integration;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Planning;

namespace MiniMes.Application.Integration;

// Spec M8 2.6: the Interface Monitor. Lists, the payload of one message, the three manual actions (rule I14:
// Admin, a reason, audited through the LastManual* columns), and the reconciliation "MES done, ERP not".

// ---------- lists ----------

public sealed record GetInboxMessagesQuery(string? Status, string? Search) : IRequest<IReadOnlyList<InboxMessageDto>>;

public sealed record GetOutboxMessagesQuery(string? Status, string? Search) : IRequest<IReadOnlyList<OutboxMessageDto>>;

public sealed class GetInboxMessagesValidator : AbstractValidator<GetInboxMessagesQuery>
{
    public GetInboxMessagesValidator()
        => RuleFor(x => x.Status).Must(s => MonitorFilter.IsValid<InboxStatus>(s))
            .WithMessage($"Status must be {InterfaceMonitorFilters.All}, {InterfaceMonitorFilters.NeedsAttention} or one of: {string.Join(", ", Enum.GetNames<InboxStatus>())}.");
}

public sealed class GetOutboxMessagesValidator : AbstractValidator<GetOutboxMessagesQuery>
{
    public GetOutboxMessagesValidator()
        => RuleFor(x => x.Status).Must(s => MonitorFilter.IsValid<OutboxStatus>(s))
            .WithMessage($"Status must be {InterfaceMonitorFilters.All}, {InterfaceMonitorFilters.NeedsAttention} or one of: {string.Join(", ", Enum.GetNames<OutboxStatus>())}.");
}

internal static class MonitorFilter
{
    public static bool IsValid<T>(string? s) where T : struct, Enum
        => string.IsNullOrEmpty(s) || s is InterfaceMonitorFilters.All or InterfaceMonitorFilters.NeedsAttention || Enum.TryParse<T>(s, out _);

    public static bool IsAll(string? s) => string.IsNullOrEmpty(s) || s == InterfaceMonitorFilters.All;
}

public sealed class GetInboxMessagesHandler(IAppDbContext db) : IRequestHandler<GetInboxMessagesQuery, IReadOnlyList<InboxMessageDto>>
{
    public async Task<IReadOnlyList<InboxMessageDto>> Handle(GetInboxMessagesQuery q, CancellationToken ct)
    {
        var rows = db.InboxMessages.AsNoTracking();
        if (q.Status == InterfaceMonitorFilters.NeedsAttention)
            rows = rows.Where(m => m.Status == InboxStatus.Failed && m.ResolvedAt == null);
        else if (!MonitorFilter.IsAll(q.Status))
        {
            var status = Enum.Parse<InboxStatus>(q.Status!);
            rows = rows.Where(m => m.Status == status);
        }
        // The order number lives in the payload: a LIKE on it is enough for a screen of the last 200 messages.
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var s = q.Search.Trim();
            rows = rows.Where(m => m.PayloadJson.Contains(s) || (m.ResultRef != null && m.ResultRef.Contains(s)));
        }
        var list = await rows.OrderByDescending(m => m.ReceivedAt).Take(InterfaceMonitorFilters.MaxRows).ToListAsync(ct);
        return list.Select(InterfaceMonitorMapping.ToDto).ToList();
    }
}

public sealed class GetOutboxMessagesHandler(IAppDbContext db) : IRequestHandler<GetOutboxMessagesQuery, IReadOnlyList<OutboxMessageDto>>
{
    public async Task<IReadOnlyList<OutboxMessageDto>> Handle(GetOutboxMessagesQuery q, CancellationToken ct)
    {
        var rows = db.OutboxMessages.AsNoTracking();
        if (q.Status == InterfaceMonitorFilters.NeedsAttention)
            rows = rows.Where(m => (m.Status == OutboxStatus.Failed || m.Status == OutboxStatus.Rejected) && m.ResolvedAt == null);
        else if (!MonitorFilter.IsAll(q.Status))
        {
            var status = Enum.Parse<OutboxStatus>(q.Status!);
            rows = rows.Where(m => m.Status == status);
        }
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var s = q.Search.Trim();
            rows = rows.Where(m => m.AggregateKey.Contains(s) || m.PayloadJson.Contains(s));
        }
        var list = await rows.OrderByDescending(m => m.Id).Take(InterfaceMonitorFilters.MaxRows).ToListAsync(ct);
        return list.Select(InterfaceMonitorMapping.ToDto).ToList();
    }
}

// ---------- one payload ----------

public sealed record GetInterfaceMessagePayloadQuery(Guid MessageId) : IRequest<InterfaceMessagePayloadDto>;

public sealed class GetInterfaceMessagePayloadHandler(IAppDbContext db) : IRequestHandler<GetInterfaceMessagePayloadQuery, InterfaceMessagePayloadDto>
{
    public async Task<InterfaceMessagePayloadDto> Handle(GetInterfaceMessagePayloadQuery q, CancellationToken ct)
    {
        var inbox = await db.InboxMessages.AsNoTracking().Where(m => m.MessageId == q.MessageId)
            .Select(m => new { m.MessageType, m.PayloadJson }).SingleOrDefaultAsync(ct);
        if (inbox is not null) return new(q.MessageId, "Inbound", inbox.MessageType, InterfaceMonitorMapping.Pretty(inbox.PayloadJson));
        var outbox = await db.OutboxMessages.AsNoTracking().Where(m => m.MessageId == q.MessageId)
            .Select(m => new { m.MessageType, m.PayloadJson }).SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException($"Interface message {q.MessageId} not found.");
        return new(q.MessageId, "Outbound", outbox.MessageType, InterfaceMonitorMapping.Pretty(outbox.PayloadJson));
    }
}

// ---------- manual actions (Admin, rule I14) ----------

public sealed record ReprocessInboxMessageCommand(Guid MessageId, string? Reason) : IRequest<InboxMessageDto>;

public sealed record ResendOutboxMessageCommand(Guid MessageId, string? Reason) : IRequest<OutboxMessageDto>;

// Inbound or outbound: the id says which.
public sealed record ResolveInterfaceMessageCommand(Guid MessageId, string? Reason) : IRequest<Unit>;

public sealed class ReprocessInboxMessageValidator : AbstractValidator<ReprocessInboxMessageCommand>
{
    public ReprocessInboxMessageValidator() => RuleFor(x => x.Reason).NotEmpty().MaximumLength(500);
}

public sealed class ResendOutboxMessageValidator : AbstractValidator<ResendOutboxMessageCommand>
{
    public ResendOutboxMessageValidator() => RuleFor(x => x.Reason).NotEmpty().MaximumLength(500);
}

public sealed class ResolveInterfaceMessageValidator : AbstractValidator<ResolveInterfaceMessageCommand>
{
    public ResolveInterfaceMessageValidator() => RuleFor(x => x.Reason).NotEmpty().MaximumLength(500);
}

// The same importer as the first receipt (step 4), on the payload kept in the inbox: the ERP does not have to send
// anything again. A Failed message that fails again stays Failed with the new error and a new answer to the ERP.
public sealed class ReprocessInboxMessageHandler(IAppDbContext db, ErpOrderImporter importer, ICurrentUser user, TimeProvider time)
    : IRequestHandler<ReprocessInboxMessageCommand, InboxMessageDto>
{
    public async Task<InboxMessageDto> Handle(ReprocessInboxMessageCommand cmd, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        await using var tx = await db.BeginTransactionAsync(ct);
        var inbox = await db.InboxMessages.SingleOrDefaultAsync(m => m.MessageId == cmd.MessageId, ct)
                    ?? throw new KeyNotFoundException($"Inbound message {cmd.MessageId} not found.");
        inbox.Reprocess(InterfaceMonitorMapping.Who(user), cmd.Reason!, now);   // only Failed and not resolved: else 422
        await importer.ApplyAsync(inbox, now, ct);
        await db.SaveChangesAsync(ct);   // two admins at once: RowVersion -> 409
        await tx.CommitAsync(ct);
        return InterfaceMonitorMapping.ToDto(inbox);
    }
}

public sealed class ResendOutboxMessageHandler(IAppDbContext db, ICurrentUser user, TimeProvider time)
    : IRequestHandler<ResendOutboxMessageCommand, OutboxMessageDto>
{
    public async Task<OutboxMessageDto> Handle(ResendOutboxMessageCommand cmd, CancellationToken ct)
    {
        var message = await db.OutboxMessages.SingleOrDefaultAsync(m => m.MessageId == cmd.MessageId, ct)
                      ?? throw new KeyNotFoundException($"Outbound message {cmd.MessageId} not found.");
        message.Resend(InterfaceMonitorMapping.Who(user), cmd.Reason!, time.GetUtcNow().UtcDateTime);   // Failed / Rejected only: else 422
        await db.SaveChangesAsync(ct);   // the dispatcher picks it up at its next tick
        return InterfaceMonitorMapping.ToDto(message);
    }
}

public sealed class ResolveInterfaceMessageHandler(IAppDbContext db, ICurrentUser user, TimeProvider time)
    : IRequestHandler<ResolveInterfaceMessageCommand, Unit>
{
    public async Task<Unit> Handle(ResolveInterfaceMessageCommand cmd, CancellationToken ct)
    {
        var (who, now) = (InterfaceMonitorMapping.Who(user), time.GetUtcNow().UtcDateTime);
        var inbox = await db.InboxMessages.SingleOrDefaultAsync(m => m.MessageId == cmd.MessageId, ct);
        if (inbox is not null) inbox.Resolve(who, cmd.Reason!, now);
        else
        {
            var outbox = await db.OutboxMessages.SingleOrDefaultAsync(m => m.MessageId == cmd.MessageId, ct)
                         ?? throw new KeyNotFoundException($"Interface message {cmd.MessageId} not found.");
            outbox.Resolve(who, cmd.Reason!, now);
        }
        await db.SaveChangesAsync(ct);
        return Unit.Value;
    }
}

// ---------- reconciliation ----------

public sealed record GetReconciliationQuery(DateTime? FromUtc, DateTime? ToUtc) : IRequest<IReadOnlyList<ReconciliationRowDto>>;

// WOs from the ERP completed in the window whose goods issue or confirmation is not settled: not Acknowledged by the
// ERP and not resolved by hand. Empty = the two systems agree for that window.
public sealed class GetReconciliationHandler(IAppDbContext db, TimeProvider time) : IRequestHandler<GetReconciliationQuery, IReadOnlyList<ReconciliationRowDto>>
{
    public const string Missing = "Missing";

    public async Task<IReadOnlyList<ReconciliationRowDto>> Handle(GetReconciliationQuery q, CancellationToken ct)
    {
        var to = q.ToUtc ?? time.GetUtcNow().UtcDateTime;
        var from = q.FromUtc ?? to.AddDays(-7);
        var wos = await db.WorkOrders.AsNoTracking()
            .Where(w => w.ExternalRef != null && (w.Status == WorkOrderStatus.Completed || w.Status == WorkOrderStatus.Closed)
                        && w.CompletedAt >= from && w.CompletedAt < to)
            .Select(w => new
            {
                w.Id, w.WoNo, w.ExternalRef, w.Status, w.CompletedAt,
                QtyGood = w.Operations.OrderByDescending(o => o.Seq).Select(o => o.QtyGood).FirstOrDefault(),
            })
            .OrderBy(w => w.CompletedAt).Take(InterfaceMonitorFilters.MaxRows).ToListAsync(ct);
        var woNos = wos.Select(w => w.WoNo).ToList();
        var messages = await db.OutboxMessages.AsNoTracking()
            .Where(m => woNos.Contains(m.AggregateKey)
                        && (m.MessageType == ErpMessageTypes.GoodsIssue || m.MessageType == ErpMessageTypes.ProductionConfirmation))
            .Select(m => new { m.AggregateKey, m.MessageType, m.Status, m.ResolvedAt, m.AckCode }).ToListAsync(ct);

        var rows = new List<ReconciliationRowDto>();
        foreach (var wo in wos)
        {
            var conf = messages.SingleOrDefault(m => m.AggregateKey == wo.WoNo && m.MessageType == ErpMessageTypes.ProductionConfirmation);
            var gi = messages.SingleOrDefault(m => m.AggregateKey == wo.WoNo && m.MessageType == ErpMessageTypes.GoodsIssue);
            bool Settled(OutboxStatus? s, DateTime? resolved) => s == OutboxStatus.Acknowledged || resolved is not null;
            if (Settled(conf?.Status, conf?.ResolvedAt) && Settled(gi?.Status, gi?.ResolvedAt)) continue;
            rows.Add(new ReconciliationRowDto(wo.WoNo, wo.ExternalRef!, wo.Status.ToString(), wo.CompletedAt, wo.QtyGood,
                conf?.Status.ToString() ?? Missing, conf?.AckCode, gi?.Status.ToString() ?? Missing));
        }
        return rows;
    }
}

// ---------- mapping ----------

internal static class InterfaceMonitorMapping
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Who(ICurrentUser user) => user.EmployeeCode ?? "system";

    public static string Pretty(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc.RootElement, Indented);
        }
        catch (JsonException) { return json; }
    }

    public static InboxMessageDto ToDto(InboxMessage m) => new(
        m.MessageId, m.MessageType, m.Source, ErpOrderNoOf(m.PayloadJson), Utc(m.ReceivedAt), m.Status.ToString(),
        m.ErrorCode, m.ErrorText, m.Attempts, Utc(m.ProcessedAt), m.ResultRef, m.IsResolved,
        m.LastManualAction?.ToString(), m.LastManualBy, m.LastManualReason, Utc(m.LastManualAt));

    public static OutboxMessageDto ToDto(OutboxMessage m) => new(
        m.Id, m.MessageId, m.MessageType, m.AggregateKey, Utc(m.CreatedAt), m.Status.ToString(), m.Attempts, Utc(m.NextAttemptAt),
        m.LastError, Utc(m.SentAt), Utc(m.AckAt), m.AckCode, m.AckText, m.IsResolved, m.NeedsAttention,
        m.LastManualAction?.ToString(), m.LastManualBy, m.LastManualReason, Utc(m.LastManualAt));

    private static string? ErpOrderNoOf(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty("erpOrderNo", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static DateTime Utc(DateTime v) => DateTime.SpecifyKind(v, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? v) => v is null ? null : Utc(v.Value);
}
