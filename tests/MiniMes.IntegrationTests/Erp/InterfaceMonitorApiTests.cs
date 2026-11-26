using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MiniMes.Contracts.Erp;
using MiniMes.Contracts.Integration;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Planning;
using MiniMes.Infrastructure.Integration;
using MiniMes.IntegrationTests.Infrastructure;

namespace MiniMes.IntegrationTests.Erp;

// Spec M8 step 8 check: the Interface Monitor API (2.6). Messages are made the way the interface makes them
// (ErpDeliveryHandler for inbound, OutboxMessage rows for outbound); the screen's calls go through HTTP with roles.
[Collection(ApiCollection.Name)]
public class InterfaceMonitorApiTests(ApiFixture api)
{
    private static readonly DateTime T0 = new(2026, 11, 26, 1, 0, 0, DateTimeKind.Utc);

    private async Task<Guid> ReceiveAsync(ProductionOrderReleased order)
    {
        var id = Guid.NewGuid();
        var handler = new ErpDeliveryHandler(api.Factory.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger<ErpDeliveryHandler>.Instance) { RetryDelays = [TimeSpan.FromMilliseconds(50)] };
        var body = JsonSerializer.SerializeToUtf8Bytes(ErpEnvelope.Wrap(order, ErpSources.Erp, T0, id), ErpJson.Options);
        Assert.Equal(DeliveryAction.Ack, await handler.HandleAsync(body, CancellationToken.None));
        return id;
    }

    private static ProductionOrderReleased Order(string orderNo) => new(orderNo, "PCB-A", 10m, "PCS", "L1", T0, T0.AddHours(8), 5);

    private Task<OutboxMessage> OutboxRowAsync(string type, string key, OutboxStatus status) => api.WithDbAsync(async db =>
    {
        var m = OutboxMessage.Create(type, key, "{\"erpOrderNo\":\"x\",\"woNo\":\"" + key + "\"}", T0);
        if (status != OutboxStatus.Pending) m.MarkSent(T0);
        if (status == OutboxStatus.Acknowledged) m.Acknowledge(T0);
        if (status == OutboxStatus.Rejected) m.Reject(ErpErrorCodes.PeriodClosed, "Period closed.", T0);
        db.OutboxMessages.Add(m);
        await db.SaveChangesAsync();
        return m;
    });

    private static Task<HttpResponseMessage> PostAsync(HttpClient c, string url, string? reason)
        => c.PostAsJsonAsync(url, new InterfaceActionRequest(reason));

    // Spec 1.3, 08:15-09:00: the cause is fixed in the MES, IT MES reprocesses the stored message, the ERP sends nothing.
    // (The cause here: order 1000123 was refused because a live WO already had it; that WO is then cancelled.)
    [Fact]
    public async Task Reprocess_runs_the_stored_order_again_once_the_cause_is_fixed()
    {
        var orderNo = ApiFixture.Unique("PO");
        await ReceiveAsync(Order(orderNo));
        var refused = await ReceiveAsync(Order(orderNo));   // ORDER_ALREADY_EXISTS
        var admin = await api.LoginAsync("admin");

        var stillRefused = await PostAsync(admin, $"/api/integration/inbox/{refused}/reprocess", "Retry before fixing");
        Assert.Equal(HttpStatusCode.OK, stillRefused.StatusCode);
        var again = (await stillRefused.Content.ReadFromJsonAsync<InboxMessageDto>())!;
        Assert.Equal(("Failed", ErpErrorCodes.OrderAlreadyExists, 2), (again.Status, again.ErrorCode, again.Attempts));

        await api.WithDbAsync(db => db.Database.ExecuteSqlAsync($"UPDATE dbo.WorkOrders SET Status = 'Cancelled' WHERE ExternalRef = {orderNo}"));
        var response = await PostAsync(admin, $"/api/integration/inbox/{refused}/reprocess", "First WO cancelled by planning");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<InboxMessageDto>())!;
        Assert.Equal(("Processed", 3, "Reprocess", "admin", "First WO cancelled by planning"),
            (dto.Status, dto.Attempts, dto.LastManualAction, dto.LastManualBy, dto.LastManualReason));
        var live = await api.WithDbAsync(db => db.WorkOrders.SingleAsync(w => w.ExternalRef == orderNo && w.Status != WorkOrderStatus.Cancelled));
        Assert.Equal((WorkOrderStatus.Draft, live.WoNo), (live.Status, dto.ResultRef));

        var audit = await api.WithDbAsync(db => db.AuditLogs.Where(a => a.TableName == "InboxMessages" && a.RecordKey == refused.ToString())
            .Select(a => a.ColumnName).ToListAsync());
        Assert.Contains("LastManualReason", audit);
    }

    [Fact]
    public async Task A_processed_message_cannot_be_reprocessed()
    {
        var id = await ReceiveAsync(Order(ApiFixture.Unique("PO")));
        var admin = await api.LoginAsync("admin");

        var response = await PostAsync(admin, $"/api/integration/inbox/{id}/reprocess", "Again");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Resend_puts_a_rejected_message_back_in_line()
    {
        var m = await OutboxRowAsync(ErpMessageTypes.ProductionConfirmation, ApiFixture.Unique("WO"), OutboxStatus.Rejected);
        var admin = await api.LoginAsync("admin");

        var response = await PostAsync(admin, $"/api/integration/outbox/{m.MessageId}/resend", "Period reopened");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dto = (await response.Content.ReadFromJsonAsync<OutboxMessageDto>())!;
        Assert.Equal(("Pending", 0, (string?)null, false), (dto.Status, dto.Attempts, dto.AckCode, dto.NeedsAttention));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,   // Pending now: nothing to resend
            (await PostAsync(admin, $"/api/integration/outbox/{m.MessageId}/resend", "Twice")).StatusCode);
    }

    [Fact]
    public async Task Resolve_takes_a_message_off_the_attention_list()
    {
        var orderNo = ApiFixture.Unique("PO");
        await ReceiveAsync(Order(orderNo));
        var refused = await ReceiveAsync(Order(orderNo));
        var admin = await api.LoginAsync("admin");
        var before = await admin.GetFromJsonAsync<List<InboxMessageDto>>($"/api/integration/inbox?status=NeedsAttention&search={orderNo}");
        Assert.Equal(refused, Assert.Single(before!).MessageId);
        Assert.Equal(orderNo, before![0].ErpOrderNo);

        var response = await PostAsync(admin, $"/api/integration/messages/{refused}/resolve", "ERP sent it twice; the first is in production");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<List<InboxMessageDto>>($"/api/integration/inbox?status=NeedsAttention&search={orderNo}"))!);
        var all = (await admin.GetFromJsonAsync<List<InboxMessageDto>>($"/api/integration/inbox?search={orderNo}"))!;
        Assert.True(all.Single(m => m.MessageId == refused).IsResolved);
        Assert.Equal(2, all.Count);
    }

    [Theory]
    [InlineData("reprocess")]
    [InlineData("resend")]
    [InlineData("resolve")]
    public async Task Every_action_needs_a_reason(string action)
    {
        var admin = await api.LoginAsync("admin");
        var url = action switch
        {
            "reprocess" => $"/api/integration/inbox/{Guid.NewGuid()}/reprocess",
            "resend" => $"/api/integration/outbox/{Guid.NewGuid()}/resend",
            _ => $"/api/integration/messages/{Guid.NewGuid()}/resolve",
        };

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(admin, url, " ")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(admin, url, "Reason")).StatusCode);
    }

    [Fact]
    public async Task Planners_look_but_only_admin_acts()
    {
        var m = await OutboxRowAsync(ErpMessageTypes.ProductionConfirmation, ApiFixture.Unique("WO"), OutboxStatus.Rejected);
        var planner = await api.LoginAsync("planner01");
        var qc = await api.LoginAsync("qc01");

        Assert.Equal(HttpStatusCode.OK, (await planner.GetAsync($"/api/integration/outbox?status=Rejected&search={m.AggregateKey}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await planner.GetAsync("/api/integration/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(planner, $"/api/integration/outbox/{m.MessageId}/resend", "Try")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await qc.GetAsync("/api/integration/inbox")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await planner.GetAsync("/api/integration/outbox?status=Lost")).StatusCode);
    }

    [Fact]
    public async Task The_payload_is_shown_pretty_printed()
    {
        var orderNo = ApiFixture.Unique("PO");
        var id = await ReceiveAsync(Order(orderNo));
        var admin = await api.LoginAsync("admin");

        var dto = (await admin.GetFromJsonAsync<InterfaceMessagePayloadDto>($"/api/integration/messages/{id}"))!;

        Assert.Equal(("Inbound", ErpMessageTypes.ProductionOrderReleased), (dto.Direction, dto.MessageType));
        Assert.Contains($"\"erpOrderNo\": \"{orderNo}\"", dto.PayloadJson);
        Assert.Contains(Environment.NewLine, dto.PayloadJson);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/integration/messages/{Guid.NewGuid()}")).StatusCode);
    }

    // Spec 1.3 "end of day": WOs from the ERP, completed, that the ERP has not booked.
    [Fact]
    public async Task Reconciliation_lists_completed_orders_the_erp_has_not_booked()
    {
        var completedAt = new DateTime(2026, 11, 20, 3, 0, 0, DateTimeKind.Utc);   // its own window: other tests complete other days
        async Task<string> CompletedWoAsync()
        {
            var orderNo = ApiFixture.Unique("PO");
            await ReceiveAsync(Order(orderNo));
            await api.WithDbAsync(db => db.Database.ExecuteSqlAsync(
                $"UPDATE dbo.WorkOrders SET Status = 'Completed', CompletedAt = {completedAt} WHERE ExternalRef = {orderNo}"));
            return await api.WithDbAsync(db => db.WorkOrders.Where(w => w.ExternalRef == orderNo).Select(w => w.WoNo).SingleAsync());
        }
        var booked = await CompletedWoAsync();
        await OutboxRowAsync(ErpMessageTypes.GoodsIssue, booked, OutboxStatus.Acknowledged);
        await OutboxRowAsync(ErpMessageTypes.ProductionConfirmation, booked, OutboxStatus.Acknowledged);
        var refused = await CompletedWoAsync();
        await OutboxRowAsync(ErpMessageTypes.GoodsIssue, refused, OutboxStatus.Acknowledged);
        await OutboxRowAsync(ErpMessageTypes.ProductionConfirmation, refused, OutboxStatus.Rejected);
        var neverSent = await CompletedWoAsync();   // completed while the interface was off
        var planner = await api.LoginAsync("planner01");

        var rows = (await planner.GetFromJsonAsync<List<ReconciliationRowDto>>(
            "/api/integration/reconciliation?from=2026-11-20T00:00:00Z&to=2026-11-21T00:00:00Z"))!;

        Assert.DoesNotContain(rows, r => r.WoNo == booked);
        var r1 = rows.Single(r => r.WoNo == refused);
        Assert.Equal(("Rejected", ErpErrorCodes.PeriodClosed, "Acknowledged"), (r1.ConfirmationStatus, r1.AckCode, r1.GoodsIssueStatus));
        var r2 = rows.Single(r => r.WoNo == neverSent);
        Assert.Equal(("Missing", "Missing"), (r2.ConfirmationStatus, r2.GoodsIssueStatus));
    }

    [Fact]
    public async Task Health_answers_with_the_interface_off()
    {
        var admin = await api.LoginAsync("admin");

        var health = (await admin.GetFromJsonAsync<IntegrationHealthDto>("/api/integration/health"))!;

        Assert.Null(health.BrokerConnected);   // this host runs with Erp:Enabled = false
    }
}
