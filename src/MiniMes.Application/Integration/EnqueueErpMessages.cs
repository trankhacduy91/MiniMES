using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MiniMes.Application.Common;
using MiniMes.Application.Planning;
using MiniMes.Contracts.Erp;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Planning;

namespace MiniMes.Application.Integration;

// Spec M8 2.3: a completed work order that came from the ERP is reported back. Two outbox rows, added to the
// completing transaction (rule I8): the goods issue first, then the confirmation (rule I11, the dispatcher sends
// by Id). Nothing is saved here: the publisher of WorkOrderCompleted saves, so both rows exist only if the
// completion does. Numbers are what actually happened (rule I9), not BOM x quantity.
public sealed class EnqueueErpMessages(IAppDbContext db, IOptions<ErpOptions> options, ILogger<EnqueueErpMessages> log)
    : INotificationHandler<WorkOrderCompleted>
{
    public async Task Handle(WorkOrderCompleted e, CancellationToken ct)
    {
        if (!options.Value.Enabled) return;
        var wo = await db.WorkOrders.AsNoTracking().Where(w => w.Id == e.WoId)
            .Select(w => new { w.WoNo, w.ExternalRef }).SingleAsync(ct);
        if (wo.ExternalRef is null) return;   // made in the MES: the ERP has no order to confirm

        var scrap = await db.Serials.CountAsync(s => s.WorkOrderId == e.WoId && s.Status == SerialStatus.Scrapped, ct);

        // Every part put on a board of this order, scrapped boards and Repair replacements included: the ERP
        // stock must lose what the line really used.
        var used = await (from c in db.SerialComponents
                          join s in db.Serials on c.SerialId equals s.Id
                          join lot in db.MaterialLots on c.LotId equals lot.Id
                          join item in db.Items on c.ItemId equals item.Id
                          where s.WorkOrderId == e.WoId
                          group c by new { item.Code, lot.LotNo, item.Uom } into g
                          select new { g.Key.Code, g.Key.LotNo, g.Key.Uom, Qty = g.Sum(c => c.Qty) })
                         .ToListAsync(ct);
        var lines = used.OrderBy(u => u.Code, StringComparer.Ordinal).ThenBy(u => u.LotNo, StringComparer.Ordinal)
            .Select(u => new GoodsIssueLine(u.Code, u.LotNo, Normalize(u.Qty), u.Uom)).ToList();

        db.OutboxMessages.Add(Message(ErpMessageTypes.GoodsIssue, wo.WoNo, new GoodsIssue(wo.ExternalRef, wo.WoNo, lines), e.At));
        db.OutboxMessages.Add(Message(ErpMessageTypes.ProductionConfirmation, wo.WoNo,
            new ProductionConfirmation(wo.ExternalRef, wo.WoNo, e.QtyGood, scrap, Final: true, e.At), e.At));
        log.LogInformation("Work order {WoNo} completed: goods issue ({Lines} lines) and confirmation ({Yield} good, {Scrap} scrap) queued for ERP order {ErpOrderNo}",
            wo.WoNo, lines.Count, e.QtyGood, scrap, wo.ExternalRef);
    }

    // SUM over decimal(28,9) comes back as 12.000000: the ERP gets 12 (same value, the scale is dropped).
    private static decimal Normalize(decimal value) => value / 1.000000000000000000000000000000000m;

    private static OutboxMessage Message<T>(string type, string woNo, T payload, DateTime at)
        => OutboxMessage.Create(type, woNo, JsonSerializer.Serialize(payload, ErpJson.Options), at);
}
