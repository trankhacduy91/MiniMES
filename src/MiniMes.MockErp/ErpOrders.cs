using System.Text.Json;
using MiniMes.Contracts.Erp;
using MiniMes.MockErp.Store;

namespace MiniMes.MockErp;

public interface IErpPublisher
{
    // Throws when the broker did not confirm the message.
    Task PublishAsync(ErpEnvelope message, string routingKey, CancellationToken ct);
}

public sealed record SendResult(string OrderNo, Guid MessageId, bool Sent, string? Error);

// What the ERP key user does (spec M8 2.5 commands). The message is saved before it is published: when the broker
// is down the order still exists and "resend" sends exactly the same message later.
public sealed class ErpOrders(ErpStore store, IErpPublisher bus, TimeProvider time)
{
    public async Task<SendResult> ReleaseAsync(string itemCode, decimal qty, string lineCode, string uom, int priority, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        OutMessage message;
        await using (var s = await store.BeginAsync(ct))
        {
            var orderNo = await s.NextOrderNoAsync(ct);
            var order = new ErpOrder(orderNo, itemCode, qty, uom, lineCode, now, now.AddHours(8), priority, OrderStatus.Released, null, null, null);
            await s.AddOrderAsync(order, ct);
            message = await SaveAsync(s, orderNo, new ProductionOrderReleased(orderNo, itemCode, qty, uom, lineCode,
                order.PlannedStartUtc, order.PlannedEndUtc, priority), now, null, ct);
            await s.CommitAsync(ct);
        }
        return await SendAsync(message, ct);
    }

    public async Task<SendResult> CancelAsync(string orderNo, string reason, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        OutMessage message;
        await using (var s = await store.BeginAsync(ct))
        {
            var order = await s.GetOrderAsync(orderNo, ct) ?? throw new InvalidOperationException($"Order {orderNo} does not exist.");
            if (order.Status == OrderStatus.Confirmed) throw new InvalidOperationException($"Order {orderNo} is already confirmed.");
            await s.SetOrderStatusAsync(orderNo, OrderStatus.Cancelled, ct);
            message = await SaveAsync(s, orderNo, new ProductionOrderCancelled(orderNo, reason), now, null, ct);
            await s.CommitAsync(ct);
        }
        return await SendAsync(message, ct);
    }

    // The last message of the order again, same MessageId: what a resend after a timeout looks like (rule I1).
    public async Task<SendResult> ResendAsync(string orderNo, CancellationToken ct)
    {
        OutMessage? message;
        await using (var s = await store.BeginAsync(ct))
            message = await s.LastOutMessageAsync(orderNo, null, ct);
        return message is null ? throw new InvalidOperationException($"Nothing was sent for order {orderNo}.") : await SendAsync(message, ct);
    }

    // The order again under a NEW MessageId: an ERP bug (or a user pressing "send" twice). Rule I3 must catch it.
    public async Task<SendResult> ResendAsNewAsync(string orderNo, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        OutMessage message;
        await using (var s = await store.BeginAsync(ct))
        {
            var last = await s.LastOutMessageAsync(orderNo, ErpMessageTypes.ProductionOrderReleased, ct)
                ?? throw new InvalidOperationException($"Order {orderNo} was never released to the MES.");
            var order = JsonSerializer.Deserialize<ErpEnvelope>(last.EnvelopeJson, ErpJson.Options)!.ReadPayload<ProductionOrderReleased>();
            message = await SaveAsync(s, orderNo, order, now, null, ct);
            await s.CommitAsync(ct);
        }
        return await SendAsync(message, ct);
    }

    public async Task SetPeriodOpenAsync(bool open, CancellationToken ct)
    {
        await using var s = await store.BeginAsync(ct);
        await s.SetPeriodOpenAsync(open, ct);
        await s.CommitAsync(ct);
    }

    private static async Task<OutMessage> SaveAsync<T>(ErpSession s, string orderNo, T payload, DateTime now, Guid? id, CancellationToken ct)
        where T : class
    {
        var envelope = ErpEnvelope.Wrap(payload, ErpSources.Erp, now, id);
        var m = new OutMessage(envelope.MessageId, orderNo, envelope.MessageType, JsonSerializer.Serialize(envelope, ErpJson.Options), now, null);
        await s.AddOutMessageAsync(m, ct);
        return m;
    }

    private async Task<SendResult> SendAsync(OutMessage m, CancellationToken ct)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<ErpEnvelope>(m.EnvelopeJson, ErpJson.Options)!;
            await bus.PublishAsync(envelope, ErpTopology.OrderRoutingKey, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SendResult(m.OrderNo, m.MessageId, false, ex.Message);
        }
        await using var s = await store.BeginAsync(ct);
        await s.MarkOutMessageSentAsync(m.MessageId, time.GetUtcNow().UtcDateTime, ct);
        await s.CommitAsync(ct);
        return new SendResult(m.OrderNo, m.MessageId, true, null);
    }
}
