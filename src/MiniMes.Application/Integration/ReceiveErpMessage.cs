using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MiniMes.Application.Common;
using MiniMes.Application.MasterData.Boms;
using MiniMes.Application.MasterData.Routings;
using MiniMes.Application.Planning;
using MiniMes.Contracts.Erp;
using MiniMes.Domain.Common;
using MiniMes.Domain.Integration;
using MiniMes.Domain.MasterData.Items;
using MiniMes.Domain.Planning;

namespace MiniMes.Application.Integration;

public enum InboundOutcome
{
    Created,      // a Draft WO exists for the order
    Cancelled,    // the WO of the order is cancelled
    Duplicate,    // this MessageId was received before: nothing done (rule I2)
    Rejected,     // stored as Failed with an error code, the ERP is told why (rules I4, I6, I7)
    Unsupported,  // not a message the MES takes (type, version, payload shape): dead-letter it
    AnswerApplied,  // an ErpAck changed the outbox row it answers (Acknowledged / Rejected)
    AnswerIgnored,  // an ErpAck for an unknown message, or one that changes nothing (repeated, late)
}

public sealed record InboundResult(InboundOutcome Outcome, string? WoNo = null, string? ErrorCode = null, string? ErrorText = null);

// Spec M8 2.2: one message from the ERP. Called by the RabbitMQ consumer (Infrastructure) in its own scope.
public sealed record ReceiveErpMessageCommand(ErpEnvelope Envelope) : IRequest<InboundResult>;

public sealed class ReceiveErpMessageHandler(IAppDbContext db, ErpOrderImporter importer, TimeProvider time,
    ILogger<ReceiveErpMessageHandler> log) : IRequestHandler<ReceiveErpMessageCommand, InboundResult>
{
    public async Task<InboundResult> Handle(ReceiveErpMessageCommand cmd, CancellationToken ct)
    {
        var e = cmd.Envelope;
        if (!ErpOrderImporter.Accepts(e.MessageType) || e.SchemaVersion != ErpEnvelope.CurrentSchemaVersion)
        {
            log.LogError("ERP message {MessageId} is {MessageType} v{SchemaVersion}: not taken by the MES", e.MessageId, e.MessageType, e.SchemaVersion);
            return new InboundResult(InboundOutcome.Unsupported, ErrorText: $"{e.MessageType} v{e.SchemaVersion} is not taken by the MES.");
        }

        var now = time.GetUtcNow().UtcDateTime;
        await using var tx = await db.BeginTransactionAsync(ct);
        var inbox = InboxMessage.Receive(e.MessageId, e.MessageType, e.SchemaVersion, e.Source, e.OccurredAtUtc,
            e.Payload.GetRawText(), now);
        db.InboxMessages.Add(inbox);
        try
        {
            await db.SaveChangesAsync(ct);   // rule I2: the primary key says whether we have seen this message
        }
        catch (ConflictException)
        {
            log.LogInformation("ERP message {MessageId} ({MessageType}) was already received: skipped", e.MessageId, e.MessageType);
            return new InboundResult(InboundOutcome.Duplicate);
        }

        var result = await importer.ApplyAsync(inbox, now, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }
}

// Applies one received message to the MES: an order becomes a Draft WO, a cancellation cancels it. Works on an
// InboxMessage in Received state, inside the caller's transaction, and leaves it Processed or Failed; a refusal
// also queues an ErpAck Rejected in the outbox (same transaction). Shared by the first receipt and Reprocess (step 8).
public sealed class ErpOrderImporter(IAppDbContext db, ISequenceNumbers sequences, PlantTimeZone plant,
    ILogger<ErpOrderImporter> log)
{
    public static bool Accepts(string messageType)
        => messageType is ErpMessageTypes.ProductionOrderReleased or ErpMessageTypes.ProductionOrderCancelled;

    public async Task<InboundResult> ApplyAsync(InboxMessage inbox, DateTime now, CancellationToken ct)
    {
        var json = JsonDocument.Parse(inbox.PayloadJson).RootElement;
        return inbox.MessageType switch
        {
            ErpMessageTypes.ProductionOrderReleased =>
                await ReleaseAsync(inbox, json.Deserialize<ProductionOrderReleased>(ErpJson.Options)!, now, ct),
            ErpMessageTypes.ProductionOrderCancelled =>
                await CancelAsync(inbox, json.Deserialize<ProductionOrderCancelled>(ErpJson.Options)!, now, ct),
            _ => throw new InvalidOperationException($"{inbox.MessageType} is not an ERP order message."),
        };
    }

    private async Task<InboundResult> ReleaseAsync(InboxMessage inbox, ProductionOrderReleased order, DateTime now, CancellationToken ct)
    {
        var facts = await FactsAsync(order, now, ct);
        var errors = ProductionOrderRules.Validate(order, facts);
        if (errors.Count > 0) return Refuse(inbox, order.ErpOrderNo, errors, now);

        var woNo = WorkOrderNumber.Format(plant.DateOf(now), await sequences.NextWorkOrderNumberAsync(ct));
        var itemId = await db.Items.Where(i => i.Code == order.ItemCode).Select(i => i.Id).SingleAsync(ct);
        var lineId = await db.Lines.Where(l => l.Code == order.LineCode).Select(l => l.Id).SingleAsync(ct);
        // Rule I5: a Draft. The planner still releases it, after checking material and line in the MES.
        // Two receipts racing past the "already exists" check: the filtered unique index refuses the second WO
        // (409); the consumer retries and the retry finds ORDER_ALREADY_EXISTS.
        var wo = WorkOrder.Create(woNo, itemId, lineId, (int)order.Qty, WorkOrderRules.AsUtc(order.PlannedStartUtc),
            WorkOrderRules.AsUtc(order.PlannedEndUtc), ProductionOrderRules.PriorityOrDefault(order.Priority),
            externalRef: order.ErpOrderNo.Trim());
        db.WorkOrders.Add(wo);
        inbox.Done(woNo, now);
        log.LogInformation("ERP order {ErpOrderNo} -> work order {WoNo} (Draft)", order.ErpOrderNo, woNo);
        return new InboundResult(InboundOutcome.Created, woNo);
    }

    private async Task<InboundResult> CancelAsync(InboxMessage inbox, ProductionOrderCancelled cancel, DateTime now, CancellationToken ct)
    {
        var orderNo = cancel.ErpOrderNo?.Trim();
        var woId = string.IsNullOrEmpty(orderNo) ? null : await db.WorkOrders
            .Where(w => w.ExternalRef == orderNo && w.Status != WorkOrderStatus.Cancelled)
            .Select(w => (int?)w.Id).SingleOrDefaultAsync(ct);
        if (woId is null)
            return Refuse(inbox, orderNo, [new ErpError(ErpErrorCodes.OrderNotFound, $"No live work order has ERP order '{orderNo}'.")], now);

        var wo = await db.LoadWorkOrderAsync(woId.Value, ct);
        var reason = string.IsNullOrWhiteSpace(cancel.Reason) ? "Cancelled in ERP" : $"ERP: {cancel.Reason.Trim()}";
        if (reason.Length > WorkOrder.ReasonMaxLength) reason = reason[..WorkOrder.ReasonMaxLength];
        try
        {
            await db.CancelWithSerialsAsync(wo, reason, ct);   // rules R7/R8 of M2, same as the planner's Cancel
        }
        catch (DomainException ex)
        {
            // Rule I7: the plant has started (or finished) it; the ERP cannot undo what happened on the floor.
            db.Entry(wo).State = EntityState.Unchanged;
            return Refuse(inbox, orderNo, [new ErpError(ErpErrorCodes.CannotCancel, $"Work order {wo.WoNo}: {ex.Message}")], now);
        }
        inbox.Done(wo.WoNo, now);
        log.LogInformation("ERP cancelled order {ErpOrderNo}: work order {WoNo} cancelled", orderNo, wo.WoNo);
        return new InboundResult(InboundOutcome.Cancelled, wo.WoNo);
    }

    // Rule I6: stored as Failed (no automatic retry: the data must be fixed first), and the ERP is told why.
    private InboundResult Refuse(InboxMessage inbox, string? erpOrderNo, IReadOnlyList<ErpError> errors, DateTime now)
    {
        var code = errors[0].Code;
        var text = string.Join("; ", errors.Select(e => $"{e.Code}: {e.Text}"));
        inbox.Fail(code, text, now);
        var key = string.IsNullOrWhiteSpace(erpOrderNo) ? "(no order number)" : erpOrderNo.Trim();
        if (key.Length > OutboxMessage.AggregateKeyMaxLength) key = key[..OutboxMessage.AggregateKeyMaxLength];
        db.OutboxMessages.Add(OutboxMessage.Create(ErpMessageTypes.ErpAck, key,
            JsonSerializer.Serialize(new ErpAck(inbox.MessageId, ErpAckResults.Rejected, code, text), ErpJson.Options), now));
        log.LogWarning("ERP message {MessageId} ({MessageType}) refused: {ErrorText}", inbox.MessageId, inbox.MessageType, text);
        return new InboundResult(InboundOutcome.Rejected, ErrorCode: code, ErrorText: text);
    }

    private async Task<ErpOrderFacts> FactsAsync(ProductionOrderReleased order, DateTime now, CancellationToken ct)
    {
        var item = string.IsNullOrWhiteSpace(order.ItemCode) ? null : await db.Items.AsNoTracking()
            .Where(i => i.Code == order.ItemCode)
            .Select(i => new { i.Id, i.Code, i.IsActive, i.Type, i.Uom }).SingleOrDefaultAsync(ct);
        var hasBom = item is not null && await db.Boms.EffectiveAt(now).AnyAsync(b => b.ItemId == item.Id, ct);
        var hasRouting = item is not null && await db.Routings.EffectiveAt(now).AnyAsync(r => r.ItemId == item.Id, ct);
        var lineActive = string.IsNullOrWhiteSpace(order.LineCode) ? null : await db.Lines
            .Where(l => l.Code == order.LineCode).Select(l => (bool?)l.IsActive).SingleOrDefaultAsync(ct);
        var orderNo = order.ErpOrderNo?.Trim();
        var existing = string.IsNullOrEmpty(orderNo) ? null : await db.WorkOrders
            .Where(w => w.ExternalRef == orderNo && w.Status != WorkOrderStatus.Cancelled)
            .Select(w => w.WoNo).FirstOrDefaultAsync(ct);
        return new ErpOrderFacts(
            item is null ? null : new ErpItemFacts(item.Code, item.IsActive, item.Type != ItemType.Raw, item.Uom),
            hasBom, hasRouting, lineActive, existing);
    }
}
