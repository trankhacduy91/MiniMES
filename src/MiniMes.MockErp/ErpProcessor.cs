using System.Text.Json;
using Microsoft.Extensions.Logging;
using MiniMes.Contracts.Erp;
using MiniMes.MockErp.Store;

namespace MiniMes.MockErp;

// What the ERP does with a message from the MES, in one SQLite transaction (spec M8 2.5). Returns the answer to
// send back (ErpAck), or null when the message needs no answer (an ErpAck from the MES).
// Rules, the same a real ERP interface follows:
//   - an id already booked is not booked again; the Accepted answer is sent again (the first one may be lost);
//   - only accepted ids are remembered, so a rejected message sent again later (after the fix) is processed again;
//   - closed posting period -> Rejected PERIOD_CLOSED, nothing booked.
public sealed class ErpProcessor(ErpStore store, TimeProvider time, ILogger<ErpProcessor> log)
{
    public async Task<ErpEnvelope?> HandleAsync(ErpEnvelope msg, CancellationToken ct)
    {
        await using var s = await store.BeginAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;

        if (msg.MessageType == ErpMessageTypes.ErpAck)
        {
            await OnMesAnswerAsync(s, msg.ReadPayload<ErpAck>(), ct);
            await s.CommitAsync(ct);
            return null;
        }

        if (await s.IsProcessedAsync(msg.MessageId, ct))
        {
            log.LogInformation("{MessageType} {MessageId} was already booked: answering Accepted again", msg.MessageType, msg.MessageId);
            return Answer(msg, ErpAckResults.Accepted, null, "Already booked.", now);
        }

        if (!await s.IsPeriodOpenAsync(ct))
            return Reject(msg, ErpErrorCodes.PeriodClosed, "The posting period is closed.", now);

        var refusal = msg.MessageType switch
        {
            ErpMessageTypes.GoodsIssue => await BookGoodsIssueAsync(s, msg.ReadPayload<GoodsIssue>(), ct),
            ErpMessageTypes.ProductionConfirmation => await BookConfirmationAsync(s, msg.ReadPayload<ProductionConfirmation>(), ct),
            _ => throw new NotSupportedException($"The ERP does not accept {msg.MessageType} from the MES."),
        };
        if (refusal is { } r) return Reject(msg, r.Code, r.Text, now);

        await s.RecordProcessedAsync(msg.MessageId, msg.MessageType, now, ct);
        await s.CommitAsync(ct);
        log.LogInformation("Booked {MessageType} {MessageId}", msg.MessageType, msg.MessageId);
        return Answer(msg, ErpAckResults.Accepted, null, null, now);
    }

    // Movement type 261: material out of stock for the order, per lot.
    private static async Task<(string Code, string Text)?> BookGoodsIssueAsync(ErpSession s, GoodsIssue gi, CancellationToken ct)
    {
        if (await s.GetOrderAsync(gi.ErpOrderNo, ct) is null) return NotFound(gi.ErpOrderNo);
        foreach (var line in gi.Lines) await s.AddStockAsync(line.ItemCode, line.LotNo, -line.Qty, ct);
        return null;
    }

    // Confirmation with automatic goods receipt (movement type 101): finished goods into stock, lot = the WO.
    private static async Task<(string Code, string Text)?> BookConfirmationAsync(ErpSession s, ProductionConfirmation c, CancellationToken ct)
    {
        var order = await s.GetOrderAsync(c.ErpOrderNo, ct);
        if (order is null) return NotFound(c.ErpOrderNo);
        await s.AddStockAsync(order.ItemCode, c.WoNo, c.YieldQty, ct);
        await s.ConfirmOrderAsync(order.OrderNo, c.YieldQty, c.ScrapQty, ct);
        return null;
    }

    private static (string, string) NotFound(string orderNo) => (ErpErrorCodes.OrderNotFound, $"Production order {orderNo} does not exist.");

    // The MES refused an order or a cancellation: note it on the order for the key user.
    private async Task OnMesAnswerAsync(ErpSession s, ErpAck ack, CancellationToken ct)
    {
        var sent = await s.GetOutMessageAsync(ack.OriginalMessageId, ct);
        if (sent is null)
        {
            log.LogWarning("Answer from the MES to unknown message {MessageId}", ack.OriginalMessageId);
            return;
        }
        // A refused order did not reach production; a refused cancellation (CANNOT_CANCEL) only gets a note:
        // the order is running in the plant, whatever the ERP thinks.
        if (ack.Result == ErpAckResults.Rejected)
            await s.SetMesNoteAsync(sent.OrderNo, $"{ack.Code}: {ack.Text}",
                sent.MessageType == ErpMessageTypes.ProductionOrderReleased ? OrderStatus.RejectedByMes : null, ct);
        log.LogInformation("MES answered {Result} {Code} to {MessageType} of order {OrderNo}",
            ack.Result, ack.Code, sent.MessageType, sent.OrderNo);
    }

    // Not remembered (the transaction is not committed): after the fix, the same message is processed again.
    private ErpEnvelope Reject(ErpEnvelope msg, string code, string text, DateTime now)
    {
        log.LogWarning("Rejected {MessageType} {MessageId}: {Code} {Text}", msg.MessageType, msg.MessageId, code, text);
        return Answer(msg, ErpAckResults.Rejected, code, text, now);
    }

    private static ErpEnvelope Answer(ErpEnvelope msg, string result, string? code, string? text, DateTime now)
        => ErpEnvelope.Wrap(new ErpAck(msg.MessageId, result, code, text), ErpSources.Erp, now);

    public static ErpEnvelope? TryRead(ReadOnlySpan<byte> body, out string? error)
    {
        try
        {
            var e = JsonSerializer.Deserialize<ErpEnvelope>(body, ErpJson.Options);
            error = e is null || e.MessageId == Guid.Empty || string.IsNullOrWhiteSpace(e.MessageType) ? "Not an ERP envelope." : null;
            return error is null ? e : null;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return null;
        }
    }
}
