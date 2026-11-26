using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MiniMes.Application.Common;
using MiniMes.Application.Integration;
using MiniMes.Contracts.Erp;
using MiniMes.Domain.Integration;
using MiniMes.Infrastructure.Integration;
using MiniMes.IntegrationTests.Infrastructure;

namespace MiniMes.IntegrationTests.Erp;

// Spec M8 step 6 check: one dispatcher pass at a time, on the real database, with a fake broker and a fake clock.
// The outbox is shared by the whole collection: each test first parks every Pending row of other tests far in the
// future (tests of one collection never run at the same time), so a pass only sees the rows of this test.
[Collection(ApiCollection.Name)]
public class OutboxDispatchTests(ApiFixture api)
{
    private static readonly DateTime T0 = new(2026, 11, 26, 2, 0, 0, DateTimeKind.Utc);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(T0));
    private readonly FakePublisher _broker = new();

    private Task ParkOtherRowsAsync() => api.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
        "UPDATE dbo.OutboxMessages SET NextAttemptAt = '9999-12-31' WHERE Status = 'Pending'"));

    private async Task<DispatchResult> PassAsync()
    {
        using var scope = api.Factory.Services.CreateScope();
        var service = new OutboxDispatchService(scope.ServiceProvider.GetRequiredService<IAppDbContext>(), _broker, _time,
            Options.Create(new ErpOptions { MaxAttempts = 10 }), NullLogger<OutboxDispatchService>.Instance) { Jitter = () => 0 };
        return await service.DispatchDueAsync(CancellationToken.None);
    }

    // A completed WO's two rows, as EnqueueErpMessages writes them (GI first).
    private async Task<(OutboxMessage Gi, OutboxMessage Conf)> CompletedAsync(string woNo)
    {
        var erpOrderNo = ApiFixture.Unique("PO");
        var gi = OutboxMessage.Create(ErpMessageTypes.GoodsIssue, woNo,
            JsonSerializer.Serialize(new GoodsIssue(erpOrderNo, woNo, [new GoodsIssueLine("RES-10K", "L1", 400m, "pcs")]), ErpJson.Options), T0);
        var conf = OutboxMessage.Create(ErpMessageTypes.ProductionConfirmation, woNo,
            JsonSerializer.Serialize(new ProductionConfirmation(erpOrderNo, woNo, 197, 3, true, T0), ErpJson.Options), T0);
        await api.WithDbAsync(db => { db.OutboxMessages.AddRange(gi, conf); return db.SaveChangesAsync(); });
        return (gi, conf);
    }

    private Task<OutboxMessage> RowAsync(Guid messageId)
        => api.WithDbAsync(db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.MessageId == messageId));

    [Fact]
    public async Task Due_messages_go_out_in_order_with_their_own_id_and_time()
    {
        await ParkOtherRowsAsync();
        var (gi, conf) = await CompletedAsync(ApiFixture.Unique("WO"));

        var result = await PassAsync();

        Assert.Equal(new DispatchResult(2, 0, 0), result);
        Assert.Equal([gi.MessageId, conf.MessageId], _broker.Sent.Select(e => e.MessageId));   // GI then confirmation, one pass
        var envelope = _broker.Sent[1];
        Assert.Equal((ErpMessageTypes.ProductionConfirmation, ErpSources.Mes, T0, 1),
            (envelope.MessageType, envelope.Source, envelope.OccurredAtUtc, envelope.SchemaVersion));
        Assert.Equal(197, envelope.ReadPayload<ProductionConfirmation>().YieldQty);
        var saved = await RowAsync(conf.MessageId);
        Assert.Equal((OutboxStatus.Sent, T0), (saved.Status, saved.SentAt));

        Assert.Equal(new DispatchResult(0, 0, 0), await PassAsync());   // Sent rows are not sent again
    }

    // Spec 2.4: 5 s, 10 s, 20 s ... between tries; nothing is sent before the time.
    [Fact]
    public async Task A_failed_publish_waits_for_the_backoff()
    {
        await ParkOtherRowsAsync();
        var (gi, _) = await CompletedAsync(ApiFixture.Unique("WO"));
        _broker.Down = true;

        await PassAsync();
        var row = await RowAsync(gi.MessageId);
        Assert.Equal((OutboxStatus.Pending, 1, T0.AddSeconds(5)), (row.Status, row.Attempts, row.NextAttemptAt));
        Assert.Equal("Broker unreachable", row.LastError);

        _time.Advance(TimeSpan.FromSeconds(4));
        var triesBefore = _broker.Tries;
        // the GI is not due yet; the confirmation is due but waits behind it (rule I11): nothing is tried
        Assert.Equal(new DispatchResult(0, 0, 1), await PassAsync());
        Assert.Equal(triesBefore, _broker.Tries);

        _time.Advance(TimeSpan.FromSeconds(1));
        await PassAsync();
        row = await RowAsync(gi.MessageId);
        Assert.Equal((2, T0.AddSeconds(15)), (row.Attempts, row.NextAttemptAt));   // +10 s after the second failure

        _broker.Down = false;
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(new DispatchResult(2, 0, 0), await PassAsync());
        row = await RowAsync(gi.MessageId);
        Assert.Equal((OutboxStatus.Sent, 2, (string?)null), (row.Status, row.Attempts, row.LastError));
    }

    // Rule I13: after MaxAttempts the message stops and waits for a person.
    [Fact]
    public async Task Ten_failed_tries_give_up()
    {
        await ParkOtherRowsAsync();
        var (gi, conf) = await CompletedAsync(ApiFixture.Unique("WO"));
        _broker.Down = true;

        for (var i = 0; i < 10; i++)
        {
            await PassAsync();
            _time.Advance(TimeSpan.FromMinutes(15));   // past any backoff
        }

        var row = await RowAsync(gi.MessageId);
        Assert.Equal((OutboxStatus.Failed, 10), (row.Status, row.Attempts));
        Assert.Equal(10, _broker.Tries);   // the confirmation never went: rule I11
        Assert.Equal(OutboxStatus.Pending, (await RowAsync(conf.MessageId)).Status);

        _broker.Down = false;
        Assert.Equal(new DispatchResult(0, 0, 1), await PassAsync());   // still waits behind the Failed GI
    }

    // Rule I11: the confirmation of a WO waits for its goods issue; other WOs are not held up.
    [Fact]
    public async Task One_stuck_work_order_does_not_hold_up_the_others()
    {
        await ParkOtherRowsAsync();
        var (giA, confA) = await CompletedAsync(ApiFixture.Unique("WO-A"));
        var (giB, confB) = await CompletedAsync(ApiFixture.Unique("WO-B"));
        _broker.FailFor = giA.MessageId;

        var result = await PassAsync();

        Assert.Equal(new DispatchResult(2, 1, 1), result);
        Assert.Equal([giB.MessageId, confB.MessageId], _broker.Sent.Select(e => e.MessageId));
        Assert.Equal(OutboxStatus.Pending, (await RowAsync(confA.MessageId)).Status);
    }

    // A person resolves the stuck GI (booked by hand in the ERP): the confirmation behind it may go.
    [Fact]
    public async Task Resolving_a_failed_message_releases_the_ones_behind_it()
    {
        await ParkOtherRowsAsync();
        var (gi, conf) = await CompletedAsync(ApiFixture.Unique("WO"));
        await api.WithDbAsync(async db =>
        {
            var m = await db.OutboxMessages.SingleAsync(x => x.MessageId == gi.MessageId);
            m.RecordFailedAttempt("broker down", T0, maxAttempts: 1, TimeSpan.Zero);   // -> Failed
            m.Resolve("admin", "GI booked by hand in ERP, doc 4900012345", T0);
            return await db.SaveChangesAsync();
        });

        Assert.Equal(new DispatchResult(1, 0, 0), await PassAsync());
        Assert.Equal(conf.MessageId, Assert.Single(_broker.Sent).MessageId);
    }

    // ---------- the ERP's answers (rule I12) ----------

    private async Task<DeliveryAction> AnswerAsync(Guid original, string result, string? code = null, string? text = null)
    {
        var handler = api.Factory.Services.GetRequiredService<ErpDeliveryHandler>();
        var body = JsonSerializer.SerializeToUtf8Bytes(
            ErpEnvelope.Wrap(new ErpAck(original, result, code, text), ErpSources.Erp, T0), ErpJson.Options);
        return await handler.HandleAsync(body, CancellationToken.None);
    }

    [Fact]
    public async Task The_erp_accepting_or_rejecting_updates_the_right_message()
    {
        await ParkOtherRowsAsync();
        var (gi, conf) = await CompletedAsync(ApiFixture.Unique("WO"));
        await PassAsync();

        Assert.Equal(DeliveryAction.Ack, await AnswerAsync(gi.MessageId, ErpAckResults.Accepted));
        Assert.Equal(DeliveryAction.Ack, await AnswerAsync(conf.MessageId, ErpAckResults.Rejected, ErpErrorCodes.PeriodClosed, "Period 2026/11 is closed."));

        Assert.Equal(OutboxStatus.Acknowledged, (await RowAsync(gi.MessageId)).Status);
        var rejected = await RowAsync(conf.MessageId);
        Assert.Equal((OutboxStatus.Rejected, ErpErrorCodes.PeriodClosed, "Period 2026/11 is closed."),
            (rejected.Status, rejected.AckCode, rejected.AckText));
        Assert.True(rejected.NeedsAttention);
    }

    // The broker took it, the ERP booked and answered before the dispatcher saved Sent.
    [Fact]
    public async Task An_answer_to_a_message_not_yet_marked_sent_is_kept()
    {
        await ParkOtherRowsAsync();
        var (gi, _) = await CompletedAsync(ApiFixture.Unique("WO"));

        await AnswerAsync(gi.MessageId, ErpAckResults.Accepted);
        await PassAsync();

        Assert.Equal(OutboxStatus.Acknowledged, (await RowAsync(gi.MessageId)).Status);
        Assert.DoesNotContain(_broker.Sent, e => e.MessageId == gi.MessageId);
    }

    [Fact]
    public async Task Late_or_unknown_answers_change_nothing_and_are_not_errors()
    {
        await ParkOtherRowsAsync();
        var (gi, _) = await CompletedAsync(ApiFixture.Unique("WO"));
        await PassAsync();
        await AnswerAsync(gi.MessageId, ErpAckResults.Accepted);

        Assert.Equal(DeliveryAction.Ack, await AnswerAsync(gi.MessageId, ErpAckResults.Rejected, ErpErrorCodes.PeriodClosed));   // late
        Assert.Equal(DeliveryAction.Ack, await AnswerAsync(Guid.NewGuid(), ErpAckResults.Accepted));                          // unknown
        Assert.Equal(DeliveryAction.DeadLetter, await AnswerAsync(gi.MessageId, "Maybe"));                                     // not a result

        Assert.Equal(OutboxStatus.Acknowledged, (await RowAsync(gi.MessageId)).Status);
    }

    // ---------- health (spec 2.6) ----------

    [Fact]
    public async Task Health_counts_what_needs_a_person_and_the_age_of_the_oldest_pending()
    {
        await ParkOtherRowsAsync();
        var (_, conf) = await CompletedAsync(ApiFixture.Unique("WO"));
        await PassAsync();
        await AnswerAsync(conf.MessageId, ErpAckResults.Rejected, ErpErrorCodes.PeriodClosed);
        await CompletedAsync(ApiFixture.Unique("WO"));   // created at T0, never sent
        _time.Advance(TimeSpan.FromMinutes(20));

        using var scope = api.Factory.Services.CreateScope();
        var handler = new GetIntegrationHealthHandler(scope.ServiceProvider.GetRequiredService<IAppDbContext>(), new NoErpBroker(),
            Options.Create(new ErpOptions { Enabled = true, PendingAlertMinutes = 15 }), _time);
        var health = await handler.Handle(new GetIntegrationHealthQuery(), CancellationToken.None);

        Assert.True(health.OutboxPending >= 2);   // the stuck WO's two rows (+ parked rows of other tests)
        Assert.True(health.OutboxRejected >= 1);
        Assert.True(health.OldestPendingMinutes >= 20);
        Assert.True(health.PendingAlert);
        Assert.Null(health.BrokerConnected);
    }

    private sealed class FakePublisher : IErpPublisher
    {
        public List<ErpEnvelope> Sent { get; } = [];
        public bool Down { get; set; }
        public Guid? FailFor { get; set; }
        public int Tries { get; private set; }

        public Task PublishAsync(ErpEnvelope message, CancellationToken ct)
        {
            Tries++;
            if (Down || message.MessageId == FailFor) throw new IOException("Broker unreachable");
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }
}
