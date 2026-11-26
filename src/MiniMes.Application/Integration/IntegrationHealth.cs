using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MiniMes.Application.Common;
using MiniMes.Contracts.Integration;
using MiniMes.Domain.Integration;

namespace MiniMes.Application.Integration;

// Is the MES connected to the broker right now? Infrastructure answers; null when the interface is off.
public interface IErpBrokerStatus
{
    bool? IsConnected { get; }
}

// Spec M8 2.6 / rule I13: the numbers IT MES looks at first. The age of the oldest Pending message says more than
// any count: 3 Pending for 10 s is normal traffic, 1 Pending for 2 hours is an interface that is down.
public sealed record GetIntegrationHealthQuery : IRequest<IntegrationHealthDto>;

public sealed class GetIntegrationHealthHandler(IAppDbContext db, IErpBrokerStatus broker, IOptions<ErpOptions> options, TimeProvider time)
    : IRequestHandler<GetIntegrationHealthQuery, IntegrationHealthDto>
{
    public async Task<IntegrationHealthDto> Handle(GetIntegrationHealthQuery q, CancellationToken ct)
    {
        var outbox = await db.OutboxMessages.AsNoTracking()
            .Where(m => m.Status == OutboxStatus.Pending
                        || ((m.Status == OutboxStatus.Failed || m.Status == OutboxStatus.Rejected) && m.ResolvedAt == null))
            .GroupBy(m => m.Status)
            .Select(g => new { Status = g.Key, Count = g.Count(), Oldest = g.Min(m => m.CreatedAt) })
            .ToListAsync(ct);
        var inboxFailed = await db.InboxMessages.CountAsync(m => m.Status == InboxStatus.Failed && m.ResolvedAt == null, ct);

        int Count(OutboxStatus s) => outbox.SingleOrDefault(o => o.Status == s)?.Count ?? 0;
        var oldest = outbox.SingleOrDefault(o => o.Status == OutboxStatus.Pending)?.Oldest;
        int? minutes = oldest is null ? null : (int)(time.GetUtcNow().UtcDateTime - oldest.Value).TotalMinutes;
        return new IntegrationHealthDto(options.Value.Enabled, broker.IsConnected,
            Count(OutboxStatus.Pending), Count(OutboxStatus.Failed), Count(OutboxStatus.Rejected), inboxFailed,
            oldest is null ? null : DateTime.SpecifyKind(oldest.Value, DateTimeKind.Utc), minutes,
            minutes >= options.Value.PendingAlertMinutes);
    }
}
