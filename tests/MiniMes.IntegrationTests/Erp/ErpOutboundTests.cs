using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MiniMes.Application.Integration;
using MiniMes.Contracts.Erp;
using MiniMes.Contracts.Material;
using MiniMes.Contracts.Planning;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Material;
using MiniMes.Domain.MasterData.Items;
using MiniMes.Domain.Planning;
using MiniMes.IntegrationTests.Execution;
using MiniMes.IntegrationTests.Infrastructure;

namespace MiniMes.IntegrationTests.Erp;

// Spec M8 step 5 check: a completed work order from the ERP queues a goods issue and a confirmation in the same
// transaction. The WO consumes a capacitor (4 per board) at SMT (seq 10) and an MCU (1 per board) at ASSY (seq 20):
// the LAST step consumes too, so the goods issue proves it is built after the last board's consumption.
// The shared host runs with Erp:Enabled = false (no broker in tests); this class switches the option on for its
// tests and off after, as ConsumptionTests does for the material gate.
[Collection(ApiCollection.Name)]
public class ErpOutboundTests : IDisposable
{
    private static readonly DateTime Received = new(2026, 11, 25, 0, 30, 0, DateTimeKind.Utc);
    private static int _nextSerial;

    private readonly ApiFixture api;
    private readonly ScanTests scan;
    private readonly ErpOptions options;

    public ErpOutboundTests(ApiFixture api)
    {
        this.api = api;
        scan = new ScanTests(api);
        options = api.Factory.Services.GetRequiredService<IOptions<ErpOptions>>().Value;
        options.Enabled = true;
    }

    public void Dispose()
    {
        options.Enabled = false;
        api.Factory.CompletionFault.FailForWoId = 0;
        GC.SuppressFinalize(this);
    }

    private sealed record Setup(int WoId, string WoNo, string? ErpOrderNo, string CapCode, string McuCode, string CapLot, string McuLot,
        List<string> Boards, HttpClient Smt, HttpClient Asm);

    private async Task<Setup> SetupAsync(int boards, bool fromErp = true)
    {
        var erpOrderNo = fromErp ? ApiFixture.Unique("PO") : null;
        var ids = await api.WithDbAsync(async db =>
        {
            Item NewItem(string prefix) => Item.Create(ApiFixture.Unique(prefix), prefix, ItemType.Raw, Units.Pieces, false, true);
            var (cap, mcu) = (NewItem("CAP"), NewItem("MCU"));
            db.Items.AddRange(cap, mcu);
            await db.SaveChangesAsync();
            var line = await db.Stations.Where(s => s.Code == "L1-SMT-01").Select(s => s.LineId).SingleAsync();
            var smt = await db.WorkCenters.SingleAsync(w => w.Code == "WC-SMT");
            var assy = await db.WorkCenters.SingleAsync(w => w.Code == "WC-ASSY");
            var pcbA = await db.Items.SingleAsync(i => i.Code == "PCB-A");
            var wo = WorkOrder.Create(ApiFixture.Unique("WO-ERP")[..15], pcbA.Id, line, boards, Received, Received.AddHours(8),
                requireFai: false, externalRef: erpOrderNo);
            wo.Release(1, 1, [new MaterialSnapshot(cap.Id, 10, 4m), new MaterialSnapshot(mcu.Id, 20, 1m)],
                [new RoutingStepSnapshot(10, "SMT", smt.Id, 20m, false, true, null), new RoutingStepSnapshot(20, "ASSY", assy.Id, 60m, false, true, null)],
                Received);
            db.WorkOrders.Add(wo);
            var (capLot, mcuLot) = (new MaterialLot(ApiFixture.Unique("L"), cap.Id, 1_000m, "SUP-T", Received, null, false),
                                    new MaterialLot(ApiFixture.Unique("L"), mcu.Id, 1_000m, "SUP-T", Received, null, false));
            db.MaterialLots.AddRange(capLot, mcuLot);
            await db.SaveChangesAsync();
            var serials = Enumerable.Range(0, boards)
                .Select(_ => SerialFormat.Build("ERPO", new DateOnly(2026, 11, 25), Interlocked.Increment(ref _nextSerial))).ToList();
            db.Serials.AddRange(serials.Select(sn => new Serial(sn, wo.Id, pcbA.Id)));
            await db.SaveChangesAsync();
            return (Id: wo.Id, WoNo: wo.WoNo, CapCode: cap.Code, McuCode: mcu.Code, CapLot: capLot.LotNo, McuLot: mcuLot.LotNo, Serials: serials);
        });
        await scan.OpenSessionAsync("L1-SMT-01", ids.Id);
        await scan.OpenSessionAsync("L1-ASM-01", ids.Id);
        var smtOp = await api.LoginOperatorAsync(stationCode: "L1-SMT-01");
        var asmOp = await api.LoginOperatorAsync(stationCode: "L1-ASM-01");
        await LoadAsync(smtOp, "L1-SMT-01", ids.CapLot);
        await LoadAsync(asmOp, "L1-ASM-01", ids.McuLot);
        return new Setup(ids.Id, ids.WoNo, erpOrderNo, ids.CapCode, ids.McuCode, ids.CapLot, ids.McuLot, ids.Serials, smtOp, asmOp);
    }

    private async Task LoadAsync(HttpClient op, string station, string lotNo)
    {
        var response = await op.PostAsJsonAsync($"/api/stations/{await scan.StationIdAsync(station)}/material-loads",
            new LoadMaterialRequest(lotNo, null, null, null));
        response.EnsureSuccessStatusCode();
    }

    private async Task RunAsync(Setup s, string board)
    {
        Assert.Equal("Ok", (await scan.ScanAsync(s.Smt, "L1-SMT-01", board)).Result);
        Assert.Equal("Ok", (await scan.ScanAsync(s.Asm, "L1-ASM-01", board)).Result);
    }

    private Task<List<OutboxMessage>> OutboxAsync(string woNo)
        => api.WithDbAsync(db => db.OutboxMessages.AsNoTracking().Where(m => m.AggregateKey == woNo).OrderBy(m => m.Id).ToListAsync());

    private Task<WorkOrderStatus> StatusAsync(int woId) => api.WithDbAsync(db => db.WorkOrders.Where(w => w.Id == woId).Select(w => w.Status).SingleAsync());

    private async Task<HttpResponseMessage> CompleteAsync(Setup s, string reason)
    {
        var supervisor = await api.LoginAsync("sup01");
        var rowVersion = await api.WithDbAsync(db => db.WorkOrders.Where(w => w.Id == s.WoId).Select(w => w.RowVersion).SingleAsync());
        return await supervisor.PostAsJsonAsync($"/api/work-orders/{s.WoId}/complete",
            new WorkOrderTransitionRequest(Convert.ToBase64String(rowVersion), reason));
    }

    private static T Payload<T>(OutboxMessage m) => JsonSerializer.Deserialize<T>(m.PayloadJson, ErpJson.Options)!;

    // The last good scan completes the WO (M2 rule R10): goods issue, then confirmation, with the last board's MCU.
    [Fact]
    public async Task The_last_good_scan_queues_a_goods_issue_and_a_confirmation()
    {
        var s = await SetupAsync(3);

        foreach (var board in s.Boards) await RunAsync(s, board);

        Assert.Equal(WorkOrderStatus.Completed, await StatusAsync(s.WoId));
        var rows = await OutboxAsync(s.WoNo);
        Assert.Equal([ErpMessageTypes.GoodsIssue, ErpMessageTypes.ProductionConfirmation], rows.Select(r => r.MessageType));   // I11 by Id
        Assert.All(rows, r => Assert.Equal(OutboxStatus.Pending, r.Status));

        var gi = Payload<GoodsIssue>(rows[0]);
        Assert.Equal((s.ErpOrderNo, s.WoNo), (gi.ErpOrderNo, gi.WoNo));
        Assert.Equal(
            new[] { new GoodsIssueLine(s.CapCode, s.CapLot, 12m, Units.Pieces), new GoodsIssueLine(s.McuCode, s.McuLot, 3m, Units.Pieces) }
                .OrderBy(l => l.ItemCode, StringComparer.Ordinal),
            gi.Lines);   // 3 MCU: the third one was consumed by the very scan that completed the order
        Assert.Contains("\"qty\":12,", rows[0].PayloadJson);   // not 12.000000000 (decimal(28,9) scale)
        var conf = Payload<ProductionConfirmation>(rows[1]);
        Assert.Equal((s.ErpOrderNo, s.WoNo, 3, 0, true), (conf.ErpOrderNo, conf.WoNo, conf.YieldQty, conf.ScrapQty, conf.Final));
    }

    // Rule I9: actual numbers. Two good, two scrapped (one after SMT: its capacitors are gone all the same).
    [Fact]
    public async Task A_supervisor_completing_short_reports_scrap_and_what_was_really_used()
    {
        var s = await SetupAsync(4);
        await RunAsync(s, s.Boards[0]);
        await RunAsync(s, s.Boards[1]);
        Assert.Equal("Ok", (await scan.ScanAsync(s.Smt, "L1-SMT-01", s.Boards[2])).Result);
        await api.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(
            "UPDATE dbo.Serials SET Status = 'Scrapped', ScrapReason = 'Test' WHERE SerialNo IN ({0}, {1})", s.Boards[2], s.Boards[3]));

        var response = await CompleteAsync(s, "2 boards scrapped, customer accepts 2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = await OutboxAsync(s.WoNo);
        var gi = Payload<GoodsIssue>(rows.Single(r => r.MessageType == ErpMessageTypes.GoodsIssue));
        Assert.Equal(12m, gi.Lines.Single(l => l.ItemCode == s.CapCode).Qty);   // 3 boards x 4, the scrapped one included
        Assert.Equal(2m, gi.Lines.Single(l => l.ItemCode == s.McuCode).Qty);
        var conf = Payload<ProductionConfirmation>(rows.Single(r => r.MessageType == ErpMessageTypes.ProductionConfirmation));
        Assert.Equal((2, 2), (conf.YieldQty, conf.ScrapQty));
    }

    [Fact]
    public async Task A_work_order_made_in_the_mes_reports_nothing()
    {
        var s = await SetupAsync(1, fromErp: false);

        await RunAsync(s, s.Boards[0]);

        Assert.Equal(WorkOrderStatus.Completed, await StatusAsync(s.WoId));
        Assert.Empty(await OutboxAsync(s.WoNo));
    }

    [Fact]
    public async Task With_the_interface_off_nothing_is_queued()
    {
        var s = await SetupAsync(1);
        options.Enabled = false;

        await RunAsync(s, s.Boards[0]);

        Assert.Equal(WorkOrderStatus.Completed, await StatusAsync(s.WoId));
        Assert.Empty(await OutboxAsync(s.WoNo));
    }

    // Rule I8: the completion and its messages are one transaction. A failure after the rows were added leaves
    // neither: the WO is still running, the outbox empty, and completing again works.
    [Fact]
    public async Task A_failed_completion_leaves_no_message_behind()
    {
        var s = await SetupAsync(2);
        await RunAsync(s, s.Boards[0]);
        api.Factory.CompletionFault.FailForWoId = s.WoId;

        var failed = await CompleteAsync(s, "1 of 2, line stopped");

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(WorkOrderStatus.InProgress, await StatusAsync(s.WoId));
        Assert.Empty(await OutboxAsync(s.WoNo));

        api.Factory.CompletionFault.FailForWoId = 0;
        Assert.Equal(HttpStatusCode.OK, (await CompleteAsync(s, "1 of 2, line stopped")).StatusCode);
        Assert.Equal(2, (await OutboxAsync(s.WoNo)).Count);
    }

    // Same rule on the automatic path: the last scan fails as a whole, the board can be scanned again.
    [Fact]
    public async Task A_failed_automatic_completion_rolls_the_last_scan_back()
    {
        var s = await SetupAsync(1);
        Assert.Equal("Ok", (await scan.ScanAsync(s.Smt, "L1-SMT-01", s.Boards[0])).Result);
        api.Factory.CompletionFault.FailForWoId = s.WoId;

        var response = await s.Asm.PostAsJsonAsync($"/api/stations/{await scan.StationIdAsync("L1-ASM-01")}/scan",
            new MiniMes.Contracts.Execution.ScanRequest(s.Boards[0], "OK", null));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(WorkOrderStatus.InProgress, await StatusAsync(s.WoId));
        Assert.Empty(await OutboxAsync(s.WoNo));
        Assert.Equal(1, await api.WithDbAsync(db => db.ScanLogs.CountAsync(l => l.SerialNo == s.Boards[0])));   // only the SMT scan

        api.Factory.CompletionFault.FailForWoId = 0;
        Assert.Equal("Ok", (await scan.ScanAsync(s.Asm, "L1-ASM-01", s.Boards[0])).Result);
        Assert.Equal(2, (await OutboxAsync(s.WoNo)).Count);
    }
}
