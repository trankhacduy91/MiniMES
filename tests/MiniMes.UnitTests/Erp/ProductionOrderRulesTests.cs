using MiniMes.Application.Integration;
using MiniMes.Contracts.Erp;

namespace MiniMes.UnitTests.Erp;

// Spec M8 step 4: rule I4, every code of docs/erp-interface.md section 3.1 once, and all errors reported together.
public class ProductionOrderRulesTests
{
    private static readonly DateTime T0 = new(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);

    private static readonly ProductionOrderReleased Good = new("1000123", "PCB-A", 200m, "PCS", "L1", T0, T0.AddHours(8), 3);
    private static readonly ErpOrderFacts AllFine = new(new ErpItemFacts("PCB-A", true, true, "PCS"), true, true, true, null);

    private static IReadOnlyList<string> Codes(ProductionOrderReleased o, ErpOrderFacts f)
        => ProductionOrderRules.Validate(o, f).Select(e => e.Code).ToList();

    [Fact]
    public void A_good_order_passes()
        => Assert.Empty(ProductionOrderRules.Validate(Good, AllFine));

    [Fact]
    public void Unit_comparison_ignores_case_and_spaces()
        => Assert.Empty(ProductionOrderRules.Validate(Good with { Uom = " pcs " }, AllFine));

    public static TheoryData<string, ProductionOrderReleased, ErpOrderFacts> OneProblem => new()
    {
        { ErpErrorCodes.InvalidOrderNo, Good with { ErpOrderNo = " " }, AllFine },
        { ErpErrorCodes.InvalidOrderNo, Good with { ErpOrderNo = new string('9', 51) }, AllFine },
        { ErpErrorCodes.OrderAlreadyExists, Good, AllFine with { ExistingWoNo = "WO-2611-00061" } },
        { ErpErrorCodes.ItemNotFound, Good with { ItemCode = "PCB-Z" }, AllFine with { Item = null, HasApprovedBom = false, HasApprovedRouting = false } },
        { ErpErrorCodes.ItemInactive, Good, AllFine with { Item = new ErpItemFacts("PCB-A", false, true, "PCS") } },
        { ErpErrorCodes.NoApprovedBom, Good, AllFine with { HasApprovedBom = false } },
        { ErpErrorCodes.NoApprovedRouting, Good, AllFine with { HasApprovedRouting = false } },
        { ErpErrorCodes.UomMismatch, Good with { Uom = "EA" }, AllFine },
        { ErpErrorCodes.LineNotFound, Good with { LineCode = "L9" }, AllFine with { LineActive = null } },
        { ErpErrorCodes.LineNotFound, Good, AllFine with { LineActive = false } },
        { ErpErrorCodes.InvalidQty, Good with { Qty = 0m }, AllFine },
        { ErpErrorCodes.InvalidQty, Good with { Qty = -5m }, AllFine },
        { ErpErrorCodes.InvalidQty, Good with { Qty = 12.5m }, AllFine },
        { ErpErrorCodes.InvalidQty, Good with { Qty = 10_001m }, AllFine },
        { ErpErrorCodes.InvalidDates, Good with { PlannedEndUtc = T0 }, AllFine },
        { ErpErrorCodes.InvalidDates, Good with { PlannedEndUtc = T0.AddHours(-1) }, AllFine },
    };

    [Theory]
    [MemberData(nameof(OneProblem))]
    public void Each_problem_has_its_code(string code, ProductionOrderReleased order, ErpOrderFacts facts)
        => Assert.Equal([code], Codes(order, facts));

    [Fact]
    public void Ten_thousand_is_still_allowed()
        => Assert.Empty(ProductionOrderRules.Validate(Good with { Qty = 10_000m }, AllFine));

    [Fact]
    public void Raw_material_is_refused_without_bom_and_routing_noise()
    {
        var raw = AllFine with { Item = new ErpItemFacts("RES-10K", true, false, "PCS"), HasApprovedBom = false, HasApprovedRouting = false };

        Assert.Equal([ErpErrorCodes.ItemNotProducible], Codes(Good with { ItemCode = "RES-10K" }, raw));
    }

    [Fact]
    public void Missing_fields_from_json_are_errors_not_crashes()
    {
        var empty = new ProductionOrderReleased(null!, null!, 0m, null!, null!, default, default, 0);
        var nothing = new ErpOrderFacts(null, false, false, null, null);

        Assert.Equal([ErpErrorCodes.InvalidOrderNo, ErpErrorCodes.ItemNotFound, ErpErrorCodes.LineNotFound,
            ErpErrorCodes.InvalidQty, ErpErrorCodes.InvalidDates], Codes(empty, nothing));
    }

    [Fact]
    public void Every_problem_is_reported_at_once()
    {
        var order = Good with { Uom = "EA", LineCode = "L9", Qty = 12.5m, PlannedEndUtc = T0 };

        var errors = ProductionOrderRules.Validate(order, AllFine with { LineActive = null, HasApprovedRouting = false });

        Assert.Equal([ErpErrorCodes.NoApprovedRouting, ErpErrorCodes.UomMismatch, ErpErrorCodes.LineNotFound,
            ErpErrorCodes.InvalidQty, ErpErrorCodes.InvalidDates], errors.Select(e => e.Code));
        Assert.Contains("'EA'", errors[1].Text);
        Assert.Contains("'PCS'", errors[1].Text);
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 1)]
    [InlineData(9, 9)]
    [InlineData(10, 5)]
    public void Priority_out_of_range_falls_back_to_normal(int given, int used)
        => Assert.Equal(used, ProductionOrderRules.PriorityOrDefault(given));
}
