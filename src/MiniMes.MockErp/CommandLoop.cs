using System.Globalization;
using Microsoft.Extensions.Hosting;
using MiniMes.MockErp.Store;

namespace MiniMes.MockErp;

// What the ERP key user types during a demo (spec M8 2.5), including the dirty cases the MES must survive.
public sealed class CommandLoop(ErpOrders orders, ErpStore store) : BackgroundService
{
    private const string Help = """
        order <item> <qty> <line> [uom] [priority]   release a production order to the MES (uom PCS, priority 5 by default)
        cancel <orderNo> [reason]                     cancel an order
        resend <orderNo>                              send the last message of the order again, SAME MessageId
        resend-new <orderNo>                          send the order again under a NEW MessageId (ERP bug)
        period close|open                             close / open the posting period (confirmations are refused when closed)
        orders                                        orders and what the MES answered
        stock                                         stock per item and lot (goods issue -, goods receipt +)
        help
        """;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Console.WriteLine("Mock ERP. Type 'help' for commands, Ctrl+C to stop.");
        while (!stoppingToken.IsCancellationRequested)
        {
            string? line;
            try { line = await Task.Run(Console.ReadLine, stoppingToken).WaitAsync(stoppingToken); }
            catch (OperationCanceledException) { return; }
            if (line is null) return;   // no console (stdin closed): keep consuming
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { Console.WriteLine(await ExecuteAsync(line, stoppingToken)); }
            catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); }
        }
    }

    public async Task<string> ExecuteAsync(string line, CancellationToken ct)
    {
        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (p[0].ToLowerInvariant())
        {
            case "order" when p.Length >= 4 && decimal.TryParse(p[2], NumberStyles.Number, CultureInfo.InvariantCulture, out var qty):
                // no checks on purpose: qty 0 or 12.5, an unknown item or line are how the MES's validation is tested
                var priority = p.Length > 5 && int.TryParse(p[5], CultureInfo.InvariantCulture, out var pr) ? pr : 5;
                return Describe("Released order", await orders.ReleaseAsync(p[1], qty, p[3], p.Length > 4 ? p[4] : "PCS", priority, ct));
            case "cancel" when p.Length >= 2:
                var reason = p.Length > 2 ? string.Join(' ', p[2..]) : "Cancelled in ERP";
                return Describe("Cancelled order", await orders.CancelAsync(p[1], reason, ct));
            case "resend" when p.Length == 2:
                return Describe("Resent (same id)", await orders.ResendAsync(p[1], ct));
            case "resend-new" when p.Length == 2:
                return Describe("Resent (new id)", await orders.ResendAsNewAsync(p[1], ct));
            case "period" when p.Length == 2 && p[1] is "close" or "open":
                await orders.SetPeriodOpenAsync(p[1] == "open", ct);
                return $"Posting period {(p[1] == "open" ? "OPEN" : "CLOSED")}.";
            case "orders":
                return await OrdersAsync(ct);
            case "stock":
                return await StockAsync(ct);
            case "help":
                return Help;
            default:
                return "Unknown or incomplete command. Type 'help'.";
        }
    }

    private static string Describe(string what, SendResult r) => r.Sent
        ? $"{what} {r.OrderNo}, message {r.MessageId} sent."
        : $"{what} {r.OrderNo}, message {r.MessageId} saved but NOT sent ({r.Error}). Use 'resend {r.OrderNo}'.";

    private async Task<string> OrdersAsync(CancellationToken ct)
    {
        await using var s = await store.BeginAsync(ct);
        var rows = await s.OrdersAsync(ct);
        if (rows.Count == 0) return "No orders.";
        return string.Join(Environment.NewLine, rows.Select(o =>
            $"{o.OrderNo}  {o.ItemCode,-10} {o.Qty,6} {o.Uom,-4} {o.LineCode,-4} {o.Status,-13}" +
            (o.YieldQty is null ? "" : $" yield {o.YieldQty} scrap {o.ScrapQty}") +
            (o.MesNote is null ? "" : $"  MES: {o.MesNote}")));
    }

    private async Task<string> StockAsync(CancellationToken ct)
    {
        await using var s = await store.BeginAsync(ct);
        var rows = await s.StockAsync(ct);
        var period = await s.IsPeriodOpenAsync(ct) ? "open" : "CLOSED";
        return rows.Count == 0
            ? $"No stock movements. Posting period {period}."
            : string.Join(Environment.NewLine, rows.Select(r => $"{r.ItemCode,-14} {r.LotNo,-16} {r.Qty,10}"))
              + $"{Environment.NewLine}Posting period {period}.";
    }
}
