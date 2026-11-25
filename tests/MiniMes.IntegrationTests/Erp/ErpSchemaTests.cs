using Microsoft.EntityFrameworkCore;
using MiniMes.Domain.Common;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Planning;
using MiniMes.IntegrationTests.Infrastructure;

namespace MiniMes.IntegrationTests.Erp;

// Spec M8 step 2 check: what the database itself guarantees for the ERP interface (rules I2, I3, I10, I14).
[Collection(ApiCollection.Name)]
public class ErpSchemaTests(ApiFixture api)
{
    private static readonly DateTime T0 = new(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);

    private Task<int> WorkOrderAsync(string externalRef) => api.WithDbAsync(async db =>
    {
        var pcbA = await db.Items.SingleAsync(i => i.Code == "PCB-A");
        var line = await db.Lines.SingleAsync(l => l.Code == "L1");
        var wo = WorkOrder.Create(ApiFixture.Unique("WO-ERP")[..15], pcbA.Id, line.Id, 10, T0, T0.AddHours(8),
            requireFai: false, externalRef: externalRef);
        db.WorkOrders.Add(wo);
        await db.SaveChangesAsync();
        return wo.Id;
    });

    private Task<long> OutboxAsync(string type, string key) => api.WithDbAsync(async db =>
    {
        var m = OutboxMessage.Create(type, key, "{}", T0);
        db.OutboxMessages.Add(m);
        await db.SaveChangesAsync();
        return m.Id;
    });

    // I3: one live WO per ERP order, even when the ERP sends the order again under a new MessageId.
    [Fact]
    public async Task One_live_work_order_per_erp_order()
    {
        var erpOrder = ApiFixture.Unique("PO");
        var first = await WorkOrderAsync(erpOrder);

        await Assert.ThrowsAsync<ConflictException>(() => WorkOrderAsync(erpOrder));

        // a cancelled WO does not count: the ERP may release the order again
        await api.WithDbAsync(db => db.Database.ExecuteSqlAsync($"UPDATE dbo.WorkOrders SET Status = 'Cancelled' WHERE Id = {first}"));
        await WorkOrderAsync(erpOrder);
    }

    [Fact]
    public async Task Work_orders_made_in_the_mes_have_no_erp_order_and_do_not_collide()
    {
        await WorkOrderAsync(" ");
        await WorkOrderAsync(" ");   // two NULLs: the filter leaves them out
    }

    // I2: the same message received twice is refused by the primary key.
    [Fact]
    public async Task The_same_message_cannot_be_received_twice()
    {
        var id = Guid.NewGuid();
        InboxMessage Receive() => InboxMessage.Receive(id, "ProductionOrderReleased", 1, "MockErp", T0, "{}", T0);
        await api.WithDbAsync(db => { db.InboxMessages.Add(Receive()); return db.SaveChangesAsync(); });

        await Assert.ThrowsAsync<ConflictException>(() => api.WithDbAsync(db => { db.InboxMessages.Add(Receive()); return db.SaveChangesAsync(); }));
    }

    // I10: one goods issue and one confirmation per WO; answers to the ERP are not limited.
    [Fact]
    public async Task One_confirmation_and_one_goods_issue_per_work_order()
    {
        var woNo = ApiFixture.Unique("WO");
        await OutboxAsync("GoodsIssue", woNo);
        await OutboxAsync("ProductionConfirmation", woNo);

        await Assert.ThrowsAsync<ConflictException>(() => OutboxAsync("ProductionConfirmation", woNo));

        var erpOrder = ApiFixture.Unique("PO");
        await OutboxAsync("ErpAck", erpOrder);
        await OutboxAsync("ErpAck", erpOrder);   // the same order refused twice
    }

    // I14: manual actions are audited, the dispatcher's own updates are not (they would flood AuditLog).
    [Fact]
    public async Task Only_manual_actions_are_audited()
    {
        var id = await OutboxAsync("GoodsIssue", ApiFixture.Unique("WO"));
        await api.WithDbAsync(async db =>
        {
            var m = await db.OutboxMessages.SingleAsync(x => x.Id == id);
            m.RecordFailedAttempt("Connection refused", T0, maxAttempts: 2, TimeSpan.FromSeconds(5));
            await db.SaveChangesAsync();
            m.RecordFailedAttempt("Connection refused", T0.AddSeconds(5), maxAttempts: 2, TimeSpan.FromSeconds(10));
            return await db.SaveChangesAsync();
        });
        Assert.Empty(await AuditRowsAsync(id));   // insert and dispatcher updates: nothing

        await api.WithDbAsync(async db =>
        {
            var m = await db.OutboxMessages.SingleAsync(x => x.Id == id);
            m.Resend("admin", "Broker back after maintenance", T0.AddHours(1));
            return await db.SaveChangesAsync();
        });

        var rows = await AuditRowsAsync(id);
        Assert.Equal(["LastManualAction", "LastManualAt", "LastManualBy", "LastManualReason"], rows.Select(r => r.ColumnName).Order());
        Assert.Contains(rows, r => (r.ColumnName, r.NewValue) == ("LastManualReason", "Broker back after maintenance"));
        Assert.Contains(rows, r => (r.ColumnName, r.NewValue) == ("LastManualAction", "Resend"));
    }

    private Task<List<(string ColumnName, string? NewValue)>> AuditRowsAsync(long outboxId) => api.WithDbAsync(async db =>
        (await db.AuditLogs.Where(a => a.TableName == "OutboxMessages" && a.RecordKey == outboxId.ToString())
            .Select(a => new { a.ColumnName, a.NewValue }).ToListAsync())
        .Select(a => (a.ColumnName, a.NewValue)).ToList());

    // A person's Resend and the dispatcher never overwrite each other's change.
    [Fact]
    public async Task Two_writers_on_one_message_one_gets_a_conflict()
    {
        var id = await OutboxAsync("GoodsIssue", ApiFixture.Unique("WO"));
        await api.WithDbAsync(async db =>
        {
            var m = await db.OutboxMessages.SingleAsync(x => x.Id == id);
            m.RecordFailedAttempt("down", T0, maxAttempts: 1, TimeSpan.Zero);   // -> Failed
            return await db.SaveChangesAsync();
        });

        await Assert.ThrowsAsync<ConflictException>(() => api.WithDbAsync(async db =>
        {
            var m = await db.OutboxMessages.SingleAsync(x => x.Id == id);
            // someone else resolves it between our read and our save
            await api.WithDbAsync(async other =>
            {
                var o = await other.OutboxMessages.SingleAsync(x => x.Id == id);
                o.Resolve("admin2", "Booked by hand", T0.AddMinutes(1));
                return await other.SaveChangesAsync();
            });
            m.Resend("admin1", "Broker back", T0.AddMinutes(2));
            return await db.SaveChangesAsync();
        }));

        var saved = await api.WithDbAsync(db => db.OutboxMessages.AsNoTracking().SingleAsync(x => x.Id == id));
        Assert.Equal((OutboxStatus.Failed, "admin2"), (saved.Status, saved.LastManualBy));
    }
}
