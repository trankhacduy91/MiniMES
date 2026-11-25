using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MiniMes.Contracts.Erp;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Planning;
using MiniMes.Infrastructure.Integration;
using MiniMes.IntegrationTests.Infrastructure;

namespace MiniMes.IntegrationTests.Erp;

// Spec M8 step 4 check: an ERP message all the way from the broker's bytes to the database, without the broker.
// ErpDeliveryHandler is what the RabbitMQ consumer calls for every delivery; its answer becomes ack / nack.
[Collection(ApiCollection.Name)]
public class ErpInboundTests(ApiFixture api)
{
    private static readonly DateTime T0 = new(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);

    private ErpDeliveryHandler Handler() => new(api.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
        TimeProvider.System, NullLogger<ErpDeliveryHandler>.Instance) { RetryDelays = [TimeSpan.FromMilliseconds(50)] };

    private static ProductionOrderReleased Order(string orderNo, string item = "PCB-A", decimal qty = 200m, string uom = "PCS",
        string line = "L1") => new(orderNo, item, qty, uom, line, T0, T0.AddHours(8), 3);

    private static byte[] Body<T>(T payload, Guid? id = null) where T : class
        => JsonSerializer.SerializeToUtf8Bytes(ErpEnvelope.Wrap(payload, ErpSources.Erp, T0, id), ErpJson.Options);

    private Task<DeliveryAction> DeliverAsync(byte[] body) => Handler().HandleAsync(body, CancellationToken.None);

    private Task<List<WorkOrder>> WorkOrdersAsync(string orderNo)
        => api.WithDbAsync(db => db.WorkOrders.AsNoTracking().Where(w => w.ExternalRef == orderNo).ToListAsync());

    private Task<InboxMessage> InboxAsync(Guid id) => api.WithDbAsync(db => db.InboxMessages.AsNoTracking().SingleAsync(m => m.MessageId == id));

    private Task<List<ErpAck>> RefusalsAsync(string orderNo) => api.WithDbAsync(async db =>
        (await db.OutboxMessages.AsNoTracking().Where(m => m.MessageType == ErpMessageTypes.ErpAck && m.AggregateKey == orderNo)
            .OrderBy(m => m.Id).Select(m => m.PayloadJson).ToListAsync())
        .Select(json => JsonSerializer.Deserialize<ErpAck>(json, ErpJson.Options)!).ToList());

    [Fact]
    public async Task A_good_order_becomes_a_draft_work_order()
    {
        var orderNo = ApiFixture.Unique("PO");
        var id = Guid.NewGuid();

        Assert.Equal(DeliveryAction.Ack, await DeliverAsync(Body(Order(orderNo), id)));

        var wo = Assert.Single(await WorkOrdersAsync(orderNo));
        Assert.Equal((WorkOrderStatus.Draft, 200, 3, T0, T0.AddHours(8), true),
            (wo.Status, wo.PlannedQty, wo.Priority, wo.PlannedStart, wo.PlannedEnd, wo.RequireFai));
        var inbox = await InboxAsync(id);
        Assert.Equal((InboxStatus.Processed, wo.WoNo, ErpMessageTypes.ProductionOrderReleased), (inbox.Status, inbox.ResultRef, inbox.MessageType));
        Assert.Contains(orderNo, inbox.PayloadJson);   // kept for Reprocess
        Assert.Empty(await RefusalsAsync(orderNo));    // accepted orders get no answer: the Draft WO is the answer
    }

    // Rule I2: the broker (or the ERP) delivers the same message again.
    [Fact]
    public async Task The_same_message_twice_makes_one_work_order()
    {
        var orderNo = ApiFixture.Unique("PO");
        var body = Body(Order(orderNo));

        Assert.Equal(DeliveryAction.Ack, await DeliverAsync(body));
        Assert.Equal(DeliveryAction.Ack, await DeliverAsync(body));   // acked: the broker must stop redelivering

        Assert.Single(await WorkOrdersAsync(orderNo));
        Assert.Empty(await RefusalsAsync(orderNo));
    }

    // Rule I3: the ERP sends the same order again under a new MessageId.
    [Fact]
    public async Task The_same_order_under_a_new_id_is_refused()
    {
        var orderNo = ApiFixture.Unique("PO");
        await DeliverAsync(Body(Order(orderNo)));
        var second = Guid.NewGuid();

        Assert.Equal(DeliveryAction.Ack, await DeliverAsync(Body(Order(orderNo), second)));

        var wo = Assert.Single(await WorkOrdersAsync(orderNo));
        var inbox = await InboxAsync(second);
        Assert.Equal((InboxStatus.Failed, ErpErrorCodes.OrderAlreadyExists), (inbox.Status, inbox.ErrorCode));
        Assert.Contains(wo.WoNo, inbox.ErrorText);
        var ack = Assert.Single(await RefusalsAsync(orderNo));
        Assert.Equal((second, ErpAckResults.Rejected, ErpErrorCodes.OrderAlreadyExists), (ack.OriginalMessageId, ack.Result, ack.Code));
    }

    // The race behind rule I3: both pass the "already exists?" read, the filtered unique index refuses the second
    // WO, the handler retries in a fresh scope and the retry reports ORDER_ALREADY_EXISTS.
    [Fact]
    public async Task Two_ids_for_one_order_at_the_same_moment_make_one_work_order()
    {
        for (var round = 0; round < 5; round++)
        {
            var orderNo = ApiFixture.Unique("PO");
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

            var actions = await Task.WhenAll(ids.Select(id => Task.Run(() => DeliverAsync(Body(Order(orderNo), id)))));

            Assert.All(actions, a => Assert.Equal(DeliveryAction.Ack, a));
            Assert.Single(await WorkOrdersAsync(orderNo));
            var statuses = new[] { (await InboxAsync(ids[0])).Status, (await InboxAsync(ids[1])).Status }.Order().ToArray();
            Assert.Equal([InboxStatus.Processed, InboxStatus.Failed], statuses);
        }
    }

    // Rules I4, I6: nothing half-made, the error is stored for the monitor and sent back to the ERP.
    [Fact]
    public async Task A_bad_order_makes_nothing_and_says_every_reason()
    {
        var orderNo = ApiFixture.Unique("PO");
        var id = Guid.NewGuid();

        Assert.Equal(DeliveryAction.Ack, await DeliverAsync(Body(Order(orderNo, qty: 12.5m, uom: "EA", line: "L9"), id)));

        Assert.Empty(await WorkOrdersAsync(orderNo));
        var inbox = await InboxAsync(id);
        Assert.Equal((InboxStatus.Failed, ErpErrorCodes.UomMismatch), (inbox.Status, inbox.ErrorCode));
        Assert.Contains(ErpErrorCodes.LineNotFound, inbox.ErrorText);
        Assert.Contains(ErpErrorCodes.InvalidQty, inbox.ErrorText);
        var ack = Assert.Single(await RefusalsAsync(orderNo));
        Assert.Equal((ErpErrorCodes.UomMismatch, inbox.ErrorText), (ack.Code, ack.Text));
        var outbox = await api.WithDbAsync(db => db.OutboxMessages.AsNoTracking().SingleAsync(m => m.AggregateKey == orderNo));
        Assert.Equal(OutboxStatus.Pending, outbox.Status);   // waits for the dispatcher (step 6)
    }

    [Fact]
    public async Task An_unknown_item_is_refused()
    {
        var orderNo = ApiFixture.Unique("PO");

        await DeliverAsync(Body(Order(orderNo, item: "PCB-NOT-IN-MES")));

        Assert.Empty(await WorkOrdersAsync(orderNo));
        Assert.Equal(ErpErrorCodes.ItemNotFound, Assert.Single(await RefusalsAsync(orderNo)).Code);
    }

    // Rule I7, the allowed case: a Draft (no output) is cancelled.
    [Fact]
    public async Task The_erp_cancels_an_order_that_has_not_started()
    {
        var orderNo = ApiFixture.Unique("PO");
        await DeliverAsync(Body(Order(orderNo)));
        var id = Guid.NewGuid();

        Assert.Equal(DeliveryAction.Ack, await DeliverAsync(Body(new ProductionOrderCancelled(orderNo, "Customer withdrew"), id)));

        var wo = Assert.Single(await WorkOrdersAsync(orderNo));
        Assert.Equal((WorkOrderStatus.Cancelled, "ERP: Customer withdrew"), (wo.Status, wo.CancelReason));
        Assert.Equal((InboxStatus.Processed, wo.WoNo), ((await InboxAsync(id)).Status, (await InboxAsync(id)).ResultRef));

        // Cancelled no longer counts (filtered index): the ERP may release the same order number again.
        Assert.Equal(DeliveryAction.Ack, await DeliverAsync(Body(Order(orderNo))));
        Assert.Equal(2, (await WorkOrdersAsync(orderNo)).Count);
    }

    // Rule I7, the refused case: the plant has finished the work order; the ERP cannot undo it.
    [Fact]
    public async Task The_erp_cannot_cancel_a_finished_work_order()
    {
        var orderNo = ApiFixture.Unique("PO");
        await DeliverAsync(Body(Order(orderNo)));
        var woId = (await WorkOrdersAsync(orderNo)).Single().Id;
        await api.WithDbAsync(db => db.Database.ExecuteSqlAsync($"UPDATE dbo.WorkOrders SET Status = 'Completed' WHERE Id = {woId}"));
        var id = Guid.NewGuid();

        Assert.Equal(DeliveryAction.Ack, await DeliverAsync(Body(new ProductionOrderCancelled(orderNo, "x"), id)));

        Assert.Equal(WorkOrderStatus.Completed, (await WorkOrdersAsync(orderNo)).Single().Status);
        Assert.Equal((InboxStatus.Failed, ErpErrorCodes.CannotCancel), ((await InboxAsync(id)).Status, (await InboxAsync(id)).ErrorCode));
        Assert.Equal(ErpErrorCodes.CannotCancel, Assert.Single(await RefusalsAsync(orderNo)).Code);
    }

    [Fact]
    public async Task Cancelling_an_order_the_mes_never_got_is_refused()
    {
        var orderNo = ApiFixture.Unique("PO");

        await DeliverAsync(Body(new ProductionOrderCancelled(orderNo, "x")));

        Assert.Equal(ErpErrorCodes.OrderNotFound, Assert.Single(await RefusalsAsync(orderNo)).Code);
    }

    // Not an envelope, not for the MES, or a version it does not know: dead-lettered, nothing stored.
    [Fact]
    public async Task Unreadable_or_foreign_messages_are_dead_lettered()
    {
        var foreign = Guid.NewGuid();
        var future = Guid.NewGuid();
        var futureBody = JsonSerializer.SerializeToUtf8Bytes(
            ErpEnvelope.Wrap(Order(ApiFixture.Unique("PO")), ErpSources.Erp, T0, future) with { SchemaVersion = 2 }, ErpJson.Options);

        Assert.Equal(DeliveryAction.DeadLetter, await DeliverAsync("{ not json"u8.ToArray()));
        Assert.Equal(DeliveryAction.DeadLetter, await DeliverAsync("{\"messageType\":\"ProductionOrderReleased\"}"u8.ToArray()));
        Assert.Equal(DeliveryAction.DeadLetter,
            await DeliverAsync(Body(new GoodsIssue("1", "WO-1", []), foreign)));   // MES -> ERP message sent the wrong way
        Assert.Equal(DeliveryAction.DeadLetter, await DeliverAsync(futureBody));

        var stored = await api.WithDbAsync(db => db.InboxMessages.CountAsync(m => m.MessageId == foreign || m.MessageId == future));
        Assert.Equal(0, stored);
    }
}
