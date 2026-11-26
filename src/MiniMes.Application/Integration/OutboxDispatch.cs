using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MiniMes.Application.Common;
using MiniMes.Contracts.Erp;
using MiniMes.Domain.Common;
using MiniMes.Domain.Integration;

namespace MiniMes.Application.Integration;

// The way out to the ERP (RabbitMQ in Infrastructure, a fake in the tests). Returns only once the broker has the
// message (publisher confirm); throws otherwise.
public interface IErpPublisher
{
    Task PublishAsync(ErpEnvelope message, CancellationToken ct);
}

public sealed record DispatchResult(int Sent, int Failed, int Waiting);

// Spec M8 2.4: one pass of the outbox dispatcher. The timer is in Infrastructure; this is the logic, testable with a
// FakeTimeProvider and a fake publisher.
//   - due rows (Pending, NextAttemptAt <= now), oldest Id first, 20 at a time;
//   - rule I11: a row waits while an earlier row of the same WO is not out yet (Pending, or Failed and not resolved);
//   - publish ok -> Sent; publish failed -> one more attempt, next try after RetryBackoff; MaxAttempts -> Failed;
//   - saved row by row: a crash in the middle loses no mark, and at worst a message goes twice (the ERP dedupes).
public sealed class OutboxDispatchService(IAppDbContext db, IErpPublisher publisher, TimeProvider time,
    IOptions<ErpOptions> options, ILogger<OutboxDispatchService> log)
{
    public const int BatchSize = 20;

    // The random part of the backoff (spec 2.4). The tests pass 0.
    public Func<double> Jitter { get; init; } = () => (Random.Shared.NextDouble() * 2 - 1) * RetryBackoff.MaxJitter;

    public async Task<DispatchResult> DispatchDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var due = await db.OutboxMessages
            .Where(m => m.Status == OutboxStatus.Pending && m.NextAttemptAt <= now)
            .OrderBy(m => m.Id).Take(BatchSize).ToListAsync(ct);
        if (due.Count == 0) return new DispatchResult(0, 0, 0);

        // Everything of these WOs that is not out yet, due or not: the rows rule I11 makes the later ones wait for.
        var keys = due.Select(m => m.AggregateKey).Distinct().ToList();
        var notOut = await db.OutboxMessages.AsNoTracking()
            .Where(m => keys.Contains(m.AggregateKey)
                        && (m.Status == OutboxStatus.Pending || (m.Status == OutboxStatus.Failed && m.ResolvedAt == null)))
            .Select(m => new { m.Id, m.AggregateKey }).ToListAsync(ct);

        var sentNow = new HashSet<long>();
        var stopped = new HashSet<string>();
        int sent = 0, failed = 0, waiting = 0;
        foreach (var m in due)
        {
            var earlier = notOut.FirstOrDefault(w => w.AggregateKey == m.AggregateKey && w.Id < m.Id && !sentNow.Contains(w.Id));
            if (stopped.Contains(m.AggregateKey) || earlier is not null)
            {
                waiting++;
                stopped.Add(m.AggregateKey);
                continue;
            }

            try
            {
                await publisher.PublishAsync(ToEnvelope(m), ct);
                m.MarkSent(now);
                sentNow.Add(m.Id);
                sent++;
                log.LogInformation("Sent {MessageType} {MessageId} of {WoNo} to the ERP", m.MessageType, m.MessageId, m.AggregateKey);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                m.RecordFailedAttempt(ex.Message, now, options.Value.MaxAttempts, RetryBackoff.Next(m.Attempts + 1, Jitter()));
                stopped.Add(m.AggregateKey);
                failed++;
                if (m.Status == OutboxStatus.Failed)
                    log.LogError("Gave up sending {MessageType} {MessageId} of {WoNo} after {Attempts} tries: {Error}",
                        m.MessageType, m.MessageId, m.AggregateKey, m.Attempts, ex.Message);
                else
                    log.LogWarning("Sending {MessageType} {MessageId} of {WoNo} failed (try {Attempts}): {Error}. Next try at {NextAttemptAt}",
                        m.MessageType, m.MessageId, m.AggregateKey, m.Attempts, ex.Message, m.NextAttemptAt);
            }

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (ConflictException)
            {
                // Changed under us: a person resent/resolved it, or the ERP answered before we saved Sent.
                // Their change stands; the next pass reads fresh rows.
                log.LogInformation("Outbox message {MessageId} changed while being sent; the next pass picks up its new state", m.MessageId);
                break;
            }
        }
        return new DispatchResult(sent, failed, waiting);
    }

    // The envelope of a row: the same MessageId and OccurredAt on every try (rule I1).
    public static ErpEnvelope ToEnvelope(OutboxMessage m)
    {
        using var doc = JsonDocument.Parse(m.PayloadJson);
        return new ErpEnvelope(m.MessageId, m.MessageType, ErpEnvelope.CurrentSchemaVersion,
            DateTime.SpecifyKind(m.CreatedAt, DateTimeKind.Utc), ErpSources.Mes, doc.RootElement.Clone());
    }
}
