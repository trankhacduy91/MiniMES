using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MiniMes.Contracts.Erp;
using MiniMes.MockErp;
using MiniMes.MockErp.Store;

namespace MiniMes.UnitTests.Erp;

// Spec M8 step 3: the mock ERP's books and rules, on a real SQLite file and a fake broker.
public sealed class MockErpTests : IAsyncLifetime
{
    private static readonly DateTime T0 = new(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mockerp-test-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(T0));
    private readonly FakePublisher _bus = new();
    private ErpStore _store = null!;

    public async Task InitializeAsync()
    {
        _store = ErpStore.ForFile(_dbPath);
        await _store.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            try { File.Delete(f); } catch (IOException) { }
        return Task.CompletedTask;
    }

    private ErpOrders Orders() => new(_store, _bus, _time);
    private ErpProcessor Processor(ErpStore? store = null) => new(store ?? _store, _time, NullLogger<ErpProcessor>.Instance);
    private ErpMessageHandler Handler() => new(Processor(), _bus, NullLogger<ErpMessageHandler>.Instance);

    private async Task<T> ReadAsync<T>(Func<ErpSession, Task<T>> read)
    {
        await using var s = await _store.BeginAsync();
        return await read(s);
    }

    private Task<decimal> StockAsync(string item, string lot)
        => ReadAsync(async s => (await s.StockAsync(default)).SingleOrDefault(r => r.ItemCode == item && r.LotNo == lot)?.Qty ?? 0m);

    private static ErpEnvelope Confirmation(string orderNo, int yieldQty = 197, int scrap = 3)
        => ErpEnvelope.Wrap(new ProductionConfirmation(orderNo, "WO-2611-00061", yieldQty, scrap, true, T0), ErpSources.Mes, T0);

    private static ErpEnvelope GoodsIssue(string orderNo) => ErpEnvelope.Wrap(new GoodsIssue(orderNo, "WO-2611-00061",
    [
        new GoodsIssueLine("RES-10K", "L261103000001", 400m, "PCS"),
        new GoodsIssueLine("SOLDER-PASTE", "L261103000007", 12.5m, "G"),
    ]), ErpSources.Mes, T0);

    private async Task<string> ReleasedOrderAsync() => (await Orders().ReleaseAsync("PCB-A", 200m, "L1", "PCS", 3, default)).OrderNo;

    // ---------- ERP -> MES ----------

    [Fact]
    public async Task Releasing_an_order_saves_it_and_publishes_it_to_the_mes()
    {
        var first = await Orders().ReleaseAsync("PCB-A", 200m, "L1", "PCS", 3, default);
        var second = await Orders().ReleaseAsync("PCB-B", 12.5m, "L9", "EA", 5, default);   // bad data goes out unchanged

        Assert.Equal(("1000001", "1000002"), (first.OrderNo, second.OrderNo));
        Assert.True(first.Sent);
        var (msg, key) = _bus.Published[0];
        Assert.Equal((ErpTopology.OrderRoutingKey, first.MessageId), (key, msg.MessageId));
        Assert.Equal(new ProductionOrderReleased("1000001", "PCB-A", 200m, "PCS", "L1", T0, T0.AddHours(8), 3),
            msg.ReadPayload<ProductionOrderReleased>());
        Assert.Equal(12.5m, _bus.Published[1].Message.ReadPayload<ProductionOrderReleased>().Qty);
        Assert.Equal(OrderStatus.Released, (await ReadAsync(s => s.GetOrderAsync("1000001", default)))!.Status);
    }

    [Fact]
    public async Task An_order_made_while_the_broker_is_down_is_kept_and_resent_with_the_same_id()
    {
        _bus.FailNext = true;
        var made = await Orders().ReleaseAsync("PCB-A", 200m, "L1", "PCS", 3, default);
        Assert.False(made.Sent);
        Assert.NotNull(made.Error);

        var resent = await Orders().ResendAsync(made.OrderNo, default);

        Assert.True(resent.Sent);
        Assert.Equal(made.MessageId, resent.MessageId);
        Assert.Equal(made.MessageId, Assert.Single(_bus.Published).Message.MessageId);
    }

    [Fact]
    public async Task Resend_new_sends_the_same_order_under_a_new_id()
    {
        var made = await Orders().ReleaseAsync("PCB-A", 200m, "L1", "PCS", 3, default);

        var again = await Orders().ResendAsNewAsync(made.OrderNo, default);

        Assert.NotEqual(made.MessageId, again.MessageId);
        Assert.Equal(_bus.Published[0].Message.ReadPayload<ProductionOrderReleased>(),
            _bus.Published[1].Message.ReadPayload<ProductionOrderReleased>());
    }

    [Fact]
    public async Task Cancel_sends_a_cancellation_and_a_confirmed_order_cannot_be_cancelled()
    {
        var orderNo = await ReleasedOrderAsync();
        await Orders().CancelAsync(orderNo, "Customer order withdrawn", default);

        Assert.Equal(new ProductionOrderCancelled(orderNo, "Customer order withdrawn"),
            _bus.Published[^1].Message.ReadPayload<ProductionOrderCancelled>());
        Assert.Equal(OrderStatus.Cancelled, (await ReadAsync(s => s.GetOrderAsync(orderNo, default)))!.Status);

        var other = await ReleasedOrderAsync();
        await Processor().HandleAsync(Confirmation(other), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Orders().CancelAsync(other, "x", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Orders().CancelAsync("9999999", "x", default));
    }

    // ---------- MES -> ERP ----------

    [Fact]
    public async Task A_confirmation_receives_the_finished_goods_and_confirms_the_order()
    {
        var orderNo = await ReleasedOrderAsync();
        var msg = Confirmation(orderNo);

        var answer = await Processor().HandleAsync(msg, default);

        var ack = answer!.ReadPayload<ErpAck>();
        Assert.Equal((msg.MessageId, ErpAckResults.Accepted), (ack.OriginalMessageId, ack.Result));
        Assert.Equal(197m, await StockAsync("PCB-A", "WO-2611-00061"));
        var order = await ReadAsync(s => s.GetOrderAsync(orderNo, default));
        Assert.Equal((OrderStatus.Confirmed, 197, 3), (order!.Status, order.YieldQty, order.ScrapQty));
    }

    [Fact]
    public async Task A_goods_issue_takes_material_out_per_lot_exactly()
    {
        var orderNo = await ReleasedOrderAsync();

        await Processor().HandleAsync(GoodsIssue(orderNo), default);

        Assert.Equal(-400m, await StockAsync("RES-10K", "L261103000001"));
        Assert.Equal(-12.5m, await StockAsync("SOLDER-PASTE", "L261103000007"));   // decimal kept as text, no 12.4999
    }

    // Rule I2 on the ERP side: the same message twice is booked once, and answered Accepted both times.
    [Fact]
    public async Task The_same_message_twice_is_booked_once()
    {
        var orderNo = await ReleasedOrderAsync();
        var msg = Confirmation(orderNo);

        var first = await Processor().HandleAsync(msg, default);
        var second = await Processor().HandleAsync(msg, default);

        Assert.Equal(197m, await StockAsync("PCB-A", "WO-2611-00061"));
        Assert.All(new[] { first!, second! }, a => Assert.Equal(ErpAckResults.Accepted, a.ReadPayload<ErpAck>().Result));
        Assert.Equal("Already booked.", second!.ReadPayload<ErpAck>().Text);
    }

    [Fact]
    public async Task The_same_message_at_the_same_moment_is_booked_once()
    {
        var orderNo = await ReleasedOrderAsync();
        var msg = Confirmation(orderNo);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => Processor().HandleAsync(msg, default))));

        Assert.Equal(197m, await StockAsync("PCB-A", "WO-2611-00061"));
    }

    [Fact]
    public async Task A_restart_does_not_forget_what_was_booked()
    {
        var orderNo = await ReleasedOrderAsync();
        var msg = Confirmation(orderNo);
        await Processor().HandleAsync(msg, default);

        var restarted = ErpStore.ForFile(_dbPath);   // a new process on the same file
        await restarted.InitializeAsync();
        await Processor(restarted).HandleAsync(msg, default);   // redelivered after the restart

        Assert.Equal(197m, await StockAsync("PCB-A", "WO-2611-00061"));
    }

    [Fact]
    public async Task A_closed_period_refuses_and_the_same_message_is_booked_once_reopened()
    {
        var orderNo = await ReleasedOrderAsync();
        var msg = Confirmation(orderNo);
        await Orders().SetPeriodOpenAsync(false, default);

        var refused = (await Processor().HandleAsync(msg, default))!.ReadPayload<ErpAck>();

        Assert.Equal((ErpAckResults.Rejected, ErpErrorCodes.PeriodClosed), (refused.Result, refused.Code));
        Assert.Equal(0m, await StockAsync("PCB-A", "WO-2611-00061"));

        await Orders().SetPeriodOpenAsync(true, default);
        var accepted = (await Processor().HandleAsync(msg, default))!.ReadPayload<ErpAck>();   // Resend: same id

        Assert.Equal(ErpAckResults.Accepted, accepted.Result);
        Assert.Null(accepted.Text);   // booked now, not "already booked": the rejection was not remembered
        Assert.Equal(197m, await StockAsync("PCB-A", "WO-2611-00061"));
    }

    [Fact]
    public async Task A_confirmation_for_an_unknown_order_is_refused()
    {
        var ack = (await Processor().HandleAsync(Confirmation("9999999"), default))!.ReadPayload<ErpAck>();

        Assert.Equal((ErpAckResults.Rejected, ErpErrorCodes.OrderNotFound), (ack.Result, ack.Code));
        Assert.Empty(await ReadAsync(s => s.StockAsync(default)));
    }

    [Fact]
    public async Task The_mes_refusing_an_order_is_noted_on_it()
    {
        var made = await Orders().ReleaseAsync("PCB-X", 200m, "L1", "PCS", 3, default);
        var refusal = ErpEnvelope.Wrap(new ErpAck(made.MessageId, ErpAckResults.Rejected, ErpErrorCodes.ItemNotFound,
            "Item PCB-X does not exist in the MES."), ErpSources.Mes, T0);

        Assert.Null(await Processor().HandleAsync(refusal, default));   // no answer to an answer

        var order = await ReadAsync(s => s.GetOrderAsync(made.OrderNo, default));
        Assert.Equal(OrderStatus.RejectedByMes, order!.Status);
        Assert.Equal("ITEM_NOT_FOUND: Item PCB-X does not exist in the MES.", order.MesNote);
    }

    // Found in the step 6 run: the MES text already reads "CODE: text; CODE: text".
    [Fact]
    public async Task A_note_from_the_mes_does_not_repeat_the_code()
    {
        var made = await Orders().ReleaseAsync("PCB-B", 150m, "L1", "EA", 3, default);
        const string text = "NO_APPROVED_BOM: Item PCB-B has no approved BOM in effect.; UOM_MISMATCH: Unit 'EA' does not match.";

        await Processor().HandleAsync(ErpEnvelope.Wrap(new ErpAck(made.MessageId, ErpAckResults.Rejected, ErpErrorCodes.NoApprovedBom, text),
            ErpSources.Mes, T0), default);

        Assert.Equal(text, (await ReadAsync(s => s.GetOrderAsync(made.OrderNo, default)))!.MesNote);
    }

    [Fact]
    public async Task The_mes_refusing_a_cancellation_keeps_the_order_status_and_notes_why()
    {
        var orderNo = await ReleasedOrderAsync();
        var cancel = await Orders().CancelAsync(orderNo, "x", default);

        await Processor().HandleAsync(ErpEnvelope.Wrap(new ErpAck(cancel.MessageId, ErpAckResults.Rejected, ErpErrorCodes.CannotCancel,
            "WO-2611-00061 already has output."), ErpSources.Mes, T0), default);

        var order = await ReadAsync(s => s.GetOrderAsync(orderNo, default));
        Assert.Equal(OrderStatus.Cancelled, order!.Status);
        Assert.StartsWith("CANNOT_CANCEL", order.MesNote);
    }

    // ---------- one delivery ----------

    [Fact]
    public async Task A_delivery_is_answered_before_it_is_acked()
    {
        var orderNo = await ReleasedOrderAsync();
        var msg = Confirmation(orderNo);
        _bus.Published.Clear();

        var ack = await Handler().HandleAsync(JsonSerializer.SerializeToUtf8Bytes(msg, ErpJson.Options), default);

        Assert.True(ack);
        var (answer, key) = Assert.Single(_bus.Published);
        Assert.Equal((ErpTopology.AckRoutingKey, msg.MessageId), (key, answer.ReadPayload<ErpAck>().OriginalMessageId));
    }

    [Fact]
    public async Task A_failed_answer_leaves_the_delivery_unacked_and_the_redelivery_answers_again()
    {
        var orderNo = await ReleasedOrderAsync();
        var body = JsonSerializer.SerializeToUtf8Bytes(Confirmation(orderNo), ErpJson.Options);
        _bus.FailNext = true;

        await Assert.ThrowsAsync<IOException>(() => Handler().HandleAsync(body, default));   // the bus nacks with requeue
        Assert.True(await Handler().HandleAsync(body, default));                            // redelivery

        Assert.Equal(197m, await StockAsync("PCB-A", "WO-2611-00061"));                     // booked once
        Assert.Equal(ErpAckResults.Accepted, _bus.Published[^1].Message.ReadPayload<ErpAck>().Result);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"messageType\":\"GoodsIssue\"}")]   // no messageId
    [InlineData("{\"messageId\":\"7d1e5c1a-0000-4000-8000-000000000123\",\"messageType\":\"ProductionOrderReleased\",\"schemaVersion\":1,\"occurredAtUtc\":\"2026-11-25T01:00:00Z\",\"source\":\"MiniMes\",\"payload\":{}}")]   // not for the ERP
    public async Task Unreadable_or_misrouted_deliveries_are_dropped(string body)
    {
        Assert.False(await Handler().HandleAsync(System.Text.Encoding.UTF8.GetBytes(body), default));
        Assert.Empty(_bus.Published);
    }

    // ---------- console ----------

    [Fact]
    public async Task Console_commands_drive_the_erp()
    {
        var loop = new CommandLoop(Orders(), _store);

        Assert.Contains("Released order 1000001", await loop.ExecuteAsync("order PCB-A 12.5 L1", default));
        Assert.Contains("CLOSED", await loop.ExecuteAsync("period close", default));
        Assert.Contains("1000001  PCB-A", await loop.ExecuteAsync("orders", default));
        Assert.Contains("Posting period CLOSED", await loop.ExecuteAsync("stock", default));
        Assert.Contains("Unknown", await loop.ExecuteAsync("order PCB-A lots L1", default));
        Assert.Equal(12.5m, _bus.Published[0].Message.ReadPayload<ProductionOrderReleased>().Qty);
    }

    private sealed class FakePublisher : IErpPublisher
    {
        public List<(ErpEnvelope Message, string RoutingKey)> Published { get; } = [];
        public bool FailNext { get; set; }

        public Task PublishAsync(ErpEnvelope message, string routingKey, CancellationToken ct)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("Broker unreachable");
            }
            lock (Published) Published.Add((message, routingKey));
            return Task.CompletedTask;
        }
    }
}
