extern alias mockerp;

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MiniMes.Application.Integration;
using MiniMes.Contracts.Erp;
using MiniMes.Contracts.Planning;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Planning;
using MiniMes.IntegrationTests.Planning;
using RabbitMQ.Client;
using ErpOrder = mockerp::MiniMes.MockErp.Store.ErpOrder;
using OrderStatus = mockerp::MiniMes.MockErp.Store.OrderStatus;

namespace MiniMes.IntegrationTests.Erp;

// Spec M8 step 7 (the module's main DoD): (a) an order goes down, (b) a broker outage loses and doubles nothing,
// (c) a message sent twice is booked once, (d) a broken message is dead-lettered without stopping the queue,
// (e) a closed posting period is refused, then accepted after a resend.
[Collection(ErpCollection.Name)]
public class ErpEndToEndTests(ErpFixture erp)
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    // ERP order -> Draft WO (consumer) -> released, started, `good` boards at the last step -> completed by a
    // supervisor below plan (so the yield is exactly `good`) -> GI + confirmation in the outbox.
    private async Task<WorkOrder> OrderAsync(decimal qty = 2)
    {
        var sent = await erp.Orders.ReleaseAsync("PCB-A", qty, "L1", "PCS", 3, default);
        Assert.True(sent.Sent, sent.Error);
        return await ErpFixture.WaitForAsync(
            () => erp.WithDbAsync(db => db.WorkOrders.AsNoTracking().SingleOrDefaultAsync(w => w.ExternalRef == sent.OrderNo)),
            wo => wo is not null, Soon, $"the work order of ERP order {sent.OrderNo}") ?? throw new InvalidOperationException();
    }

    private async Task<HttpResponseMessage> CompleteAsync(WorkOrder draft, int good)
    {
        var planner = await erp.LoginAsync("planner01");
        var dto = (await planner.GetFromJsonAsync<WorkOrderDetailDto>($"/api/work-orders/{draft.Id}"))!;
        await ReleaseWorkOrderTests.ReleaseOkAsync(planner, dto);
        await erp.WithDbAsync(async db =>
        {
            var wo = await db.WorkOrders.SingleAsync(w => w.Id == draft.Id);
            wo.Start(DateTime.UtcNow);   // stands for the first scan; the scans themselves are tested in M3
            await db.SaveChangesAsync();
            var lastSeq = await db.WorkOrderOperations.Where(o => o.WorkOrderId == draft.Id).MaxAsync(o => o.Seq);
            return await db.WorkOrderOperations.Where(o => o.WorkOrderId == draft.Id && o.Seq == lastSeq)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.QtyGood, good));
        });
        var supervisor = await erp.LoginAsync("sup01");
        var rowVersion = await erp.WithDbAsync(db => db.WorkOrders.Where(w => w.Id == draft.Id).Select(w => w.RowVersion).SingleAsync());
        return await supervisor.PostAsJsonAsync($"/api/work-orders/{draft.Id}/complete",
            new WorkOrderTransitionRequest(Convert.ToBase64String(rowVersion), $"{good} good, end-to-end test"));
    }

    private Task<List<OutboxMessage>> OutboxAsync(string woNo)
        => erp.WithDbAsync(db => db.OutboxMessages.AsNoTracking().Where(m => m.AggregateKey == woNo).OrderBy(m => m.Id).ToListAsync());

    private Task<List<OutboxMessage>> OutboxUntilAsync(string woNo, OutboxStatus status, TimeSpan timeout)
        => ErpFixture.WaitForAsync(() => OutboxAsync(woNo), rows => rows.Count == 2 && rows.All(r => r.Status == status),
            timeout, $"both messages of {woNo} {status}");

    private async Task<decimal> StockAsync(string item, string lot)
    {
        await using var s = await erp.Books.BeginAsync();
        return (await s.StockAsync(default)).SingleOrDefault(r => r.ItemCode == item && r.LotNo == lot)?.Qty ?? 0m;
    }

    private async Task<ErpOrder> ErpOrderAsync(string orderNo)
    {
        await using var s = await erp.Books.BeginAsync();
        return (await s.GetOrderAsync(orderNo, default))!;
    }

    // (a) + the happy path up: each message reaches the ERP once, both end Acknowledged, the books show it.
    [Fact]
    public async Task An_order_goes_down_and_its_result_comes_back_up()
    {
        var clock = Stopwatch.StartNew();
        var wo = await OrderAsync();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Draft WO after {clock.Elapsed}");   // spec: <= 5 s
        Assert.Equal(WorkOrderStatus.Draft, wo.Status);

        Assert.Equal(HttpStatusCode.OK, (await CompleteAsync(wo, good: 2)).StatusCode);
        var rows = await OutboxUntilAsync(wo.WoNo, OutboxStatus.Acknowledged, Soon);

        Assert.All(rows, r => Assert.Equal(1, erp.Deliveries.GetValueOrDefault(r.MessageId)));
        Assert.Equal(2m, await StockAsync("PCB-A", wo.WoNo));
        var order = await ErpOrderAsync(wo.ExternalRef!);
        Assert.Equal((OrderStatus.Confirmed, 2, 0), (order.Status, order.YieldQty, order.ScrapQty));
    }

    // (b) Rule I8 + the backoff: RabbitMQ is down when the WO completes. The plant is not stopped (Complete works),
    // the messages wait in the outbox, and go out once - not lost, not doubled - when the broker is back.
    [Fact]
    public async Task A_broker_outage_loses_nothing_and_doubles_nothing()
    {
        var wo = await OrderAsync();
        await erp.StopBrokerAsync();
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await CompleteAsync(wo, good: 1)).StatusCode);   // the MES does not need the ERP to work
            var waiting = await ErpFixture.WaitForAsync(() => OutboxAsync(wo.WoNo), r => r.Count == 2 && r[0].Attempts > 0,
                Soon, "a failed try while the broker is down");
            Assert.All(waiting, r => Assert.Equal(OutboxStatus.Pending, r.Status));
            Assert.NotNull(waiting[0].LastError);
            await Task.Delay(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await erp.StartBrokerAsync();
        }

        var rows = await OutboxUntilAsync(wo.WoNo, OutboxStatus.Acknowledged, TimeSpan.FromSeconds(120));
        Assert.All(rows, r => Assert.Equal(1, erp.Deliveries.GetValueOrDefault(r.MessageId)));
        Assert.Equal(1m, await StockAsync("PCB-A", wo.WoNo));
    }

    // (c) At-least-once delivery + idempotent receiver = booked once. The same message reaches the ERP twice
    // (a resend after a lost confirm, an operator pressing Resend...): booked once, answered twice, Acknowledged.
    [Fact]
    public async Task The_same_message_sent_twice_is_booked_once()
    {
        var wo = await OrderAsync();
        Assert.Equal(HttpStatusCode.OK, (await CompleteAsync(wo, good: 2)).StatusCode);
        var rows = await OutboxUntilAsync(wo.WoNo, OutboxStatus.Acknowledged, Soon);
        var confirmation = rows.Single(r => r.MessageType == ErpMessageTypes.ProductionConfirmation);

        var publisher = erp.Factory.Services.GetRequiredService<IErpPublisher>();
        await publisher.PublishAsync(OutboxDispatchService.ToEnvelope(confirmation), CancellationToken.None);   // the same id again

        await ErpFixture.WaitForAsync(() => Task.FromResult(erp.Deliveries.GetValueOrDefault(confirmation.MessageId)), n => n == 2,
            Soon, "the second delivery");
        await Task.Delay(1000);   // its answer ("Already booked") comes back and changes nothing
        Assert.Equal(2m, await StockAsync("PCB-A", wo.WoNo));
        Assert.Equal(OutboxStatus.Acknowledged, (await OutboxAsync(wo.WoNo)).Single(r => r.Id == confirmation.Id).Status);
    }

    // (c') The dispatcher "dies" right after the broker confirmed the goods issue, before saving Sent. However the
    // race between its retry and the ERP's answer goes, the end state is the same: Acknowledged, booked once.
    [Fact]
    public async Task A_crash_after_publishing_still_ends_booked_once()
    {
        var wo = await OrderAsync();
        erp.Factory.PublishFault.CrashAfterNextPublishes(1);

        Assert.Equal(HttpStatusCode.OK, (await CompleteAsync(wo, good: 2)).StatusCode);
        var rows = await OutboxUntilAsync(wo.WoNo, OutboxStatus.Acknowledged, Soon);

        var gi = rows.Single(r => r.MessageType == ErpMessageTypes.GoodsIssue);
        Assert.InRange(erp.Deliveries.GetValueOrDefault(gi.MessageId), 1, 2);
        Assert.Equal(2m, await StockAsync("PCB-A", wo.WoNo));
    }

    // (d) Not an envelope: dead-lettered, and the consumer goes on with the next message.
    [Fact]
    public async Task A_broken_message_is_dead_lettered_and_the_queue_goes_on()
    {
        var factory = new ConnectionFactory { HostName = "localhost", Port = erp.Port, UserName = ErpFixture.UserName, Password = ErpFixture.Password };
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        var before = (await channel.QueueDeclarePassiveAsync(ErpTopology.MesInboundDeadLetterQueue)).MessageCount;

        await channel.BasicPublishAsync(ErpTopology.ErpExchange, ErpTopology.OrderRoutingKey, "{ this is not an envelope"u8.ToArray());

        await ErpFixture.WaitForAsync(async () => (await channel.QueueDeclarePassiveAsync(ErpTopology.MesInboundDeadLetterQueue)).MessageCount,
            n => n == before + 1, Soon, "the broken message in the dead-letter queue");
        var wo = await OrderAsync();   // the next good order is processed
        Assert.Equal(WorkOrderStatus.Draft, wo.Status);
    }

    // (e) Rule I12: the ERP refuses (period closed), the MES shows Rejected; after the fix a resend with the SAME ids
    // is processed (the ERP remembers only accepted ids) and ends Acknowledged.
    [Fact]
    public async Task A_closed_period_is_refused_then_booked_after_a_resend()
    {
        var wo = await OrderAsync();
        await erp.Orders.SetPeriodOpenAsync(false, default);
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await CompleteAsync(wo, good: 2)).StatusCode);
            var rejected = await OutboxUntilAsync(wo.WoNo, OutboxStatus.Rejected, Soon);
            Assert.All(rejected, r => Assert.Equal(ErpErrorCodes.PeriodClosed, r.AckCode));
            Assert.Equal(0m, await StockAsync("PCB-A", wo.WoNo));
        }
        finally
        {
            await erp.Orders.SetPeriodOpenAsync(true, default);
        }

        await erp.WithDbAsync(async db =>
        {
            foreach (var m in await db.OutboxMessages.Where(m => m.AggregateKey == wo.WoNo).OrderBy(m => m.Id).ToListAsync())
                m.Resend("admin", "Posting period reopened by the ERP key user", DateTime.UtcNow);   // the monitor's button (step 8)
            return await db.SaveChangesAsync();
        });

        var rows = await OutboxUntilAsync(wo.WoNo, OutboxStatus.Acknowledged, Soon);
        Assert.All(rows, r => Assert.Equal(2, erp.Deliveries.GetValueOrDefault(r.MessageId)));   // refused once, booked once
        Assert.Equal(2m, await StockAsync("PCB-A", wo.WoNo));
    }
}
