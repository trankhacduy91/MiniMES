using MiniMes.Contracts.Erp;
using MiniMes.Domain.Planning;

namespace MiniMes.Application.Integration;

public sealed record ErpError(string Code, string Text);

// What the database says about an incoming order, read before the rules run (spec M8 rule I4).
public sealed record ErpItemFacts(string Code, bool IsActive, bool IsProducible, string Uom);

public sealed record ErpOrderFacts(
    ErpItemFacts? Item,           // null = no item with that code
    bool HasApprovedBom,          // approved and in effect now (the Release gate of M2, rule R1)
    bool HasApprovedRouting,
    bool? LineActive,             // null = no line with that code
    string? ExistingWoNo);        // a live WO (not Cancelled) already has this ERP order number (rule I3)

// Rule I4: an order is checked as a whole and every problem is reported at once, so the ERP key user fixes the
// order in one go instead of one error per round trip. Pure: the unit tests need no database.
public static class ProductionOrderRules
{
    public const int OrderNoMaxLength = WorkOrder.ExternalRefMaxLength;

    // The payload comes from JSON: a missing field arrives as null even where the record says string.
    public static IReadOnlyList<ErpError> Validate(ProductionOrderReleased order, ErpOrderFacts facts)
    {
        var errors = new List<ErpError>();
        void Add(string code, string text) => errors.Add(new ErpError(code, text));

        if (string.IsNullOrWhiteSpace(order.ErpOrderNo) || order.ErpOrderNo.Trim().Length > OrderNoMaxLength)
            Add(ErpErrorCodes.InvalidOrderNo, $"The ERP order number is required, at most {OrderNoMaxLength} characters.");
        else if (facts.ExistingWoNo is not null)
            Add(ErpErrorCodes.OrderAlreadyExists, $"Order {order.ErpOrderNo} is already work order {facts.ExistingWoNo}.");

        var item = facts.Item;
        if (item is null)
            Add(ErpErrorCodes.ItemNotFound, $"Item '{order.ItemCode}' does not exist in the MES.");
        else
        {
            if (!item.IsActive) Add(ErpErrorCodes.ItemInactive, $"Item {item.Code} is inactive in the MES.");
            if (!item.IsProducible) Add(ErpErrorCodes.ItemNotProducible, $"Item {item.Code} is raw material; it is bought, not made.");
            else
            {
                // a raw material has no BOM by design: the producible error above says it all
                if (!facts.HasApprovedBom) Add(ErpErrorCodes.NoApprovedBom, $"Item {item.Code} has no approved BOM in effect.");
                if (!facts.HasApprovedRouting) Add(ErpErrorCodes.NoApprovedRouting, $"Item {item.Code} has no approved routing in effect.");
            }
            // no conversion: PCS vs EA, G vs KG are a master data disagreement to fix, not to guess
            if (!string.Equals(order.Uom?.Trim(), item.Uom, StringComparison.OrdinalIgnoreCase))
                Add(ErpErrorCodes.UomMismatch, $"Unit '{order.Uom}' does not match the MES unit '{item.Uom}' of {item.Code}.");
        }

        if (facts.LineActive is not true)
            Add(ErpErrorCodes.LineNotFound, facts.LineActive is null
                ? $"Line '{order.LineCode}' does not exist in the MES."
                : $"Line {order.LineCode} is inactive in the MES.");

        if (order.Qty <= 0 || order.Qty != decimal.Truncate(order.Qty) || order.Qty > MaxQty)
            Add(ErpErrorCodes.InvalidQty, $"Quantity {order.Qty} must be a whole number from 1 to {MaxQty} (one serial per unit).");

        if (order.PlannedEndUtc <= order.PlannedStartUtc)
            Add(ErpErrorCodes.InvalidDates, "The planned end must be after the planned start.");

        return errors;
    }

    // The M2 limit: Release makes one serial per unit in one transaction.
    public const int MaxQty = Planning.WorkOrderRules.MaxPlannedQty;

    // Out of range is not worth refusing an order for: the planner changes it in the MES anyway.
    public static int PriorityOrDefault(int priority)
        => priority is >= WorkOrder.MinPriority and <= WorkOrder.MaxPriority ? priority : WorkOrder.DefaultPriority;
}
