using MiniMes.Domain.Common;
using MiniMes.Domain.Integration;
using MiniMes.Domain.Planning;

namespace MiniMes.UnitTests.Erp;

// Spec M8 step 2: the inbox/outbox state machines (2.2, 2.4), the retry backoff, and WorkOrder.ExternalRef.
public class InterfaceMessageTests
{
    private static readonly DateTime T0 = new(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);

    private static OutboxMessage Pending() => OutboxMessage.Create("ProductionConfirmation", "WO-2611-00061", "{}", T0);

    private static OutboxMessage Failed()
    {
        var m = Pending();
        m.RecordFailedAttempt("broker down", T0, maxAttempts: 1, TimeSpan.Zero);
        return m;
    }

    private static OutboxMessage Rejected()
    {
        var m = Pending();
        m.MarkSent(T0);
        m.Reject("PERIOD_CLOSED", "Period 2026/10 is closed.", T0.AddSeconds(1));
        return m;
    }

    // ---------- RetryBackoff ----------

    [Theory]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(4, 40)]
    [InlineData(5, 80)]
    [InlineData(6, 160)]
    [InlineData(7, 320)]
    [InlineData(8, 600)]       // 640 s capped at 10 min
    [InlineData(12, 600)]
    [InlineData(1000, 600)]    // no overflow
    public void Backoff_doubles_from_five_seconds_up_to_ten_minutes(int attempt, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), RetryBackoff.Next(attempt, 0));

    [Theory]
    [InlineData(1, -0.2, 4)]
    [InlineData(1, 0.2, 6)]
    [InlineData(8, 0.2, 720)]  // jitter after the cap: the longest wait is 12 min
    [InlineData(8, -0.2, 480)]
    public void Jitter_scales_the_delay_by_at_most_twenty_percent(int attempt, double jitter, int seconds)
        => Assert.Equal(TimeSpan.FromSeconds(seconds), RetryBackoff.Next(attempt, jitter));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0.21)]
    [InlineData(1, -0.21)]
    [InlineData(1, double.NaN)]
    public void Backoff_refuses_a_bad_attempt_or_jitter(int attempt, double jitter)
        => Assert.Throws<DomainException>(() => RetryBackoff.Next(attempt, jitter));

    // ---------- OutboxMessage ----------

    [Fact]
    public void A_new_message_is_pending_and_due_at_once()
    {
        var m = Pending();

        Assert.Equal(OutboxStatus.Pending, m.Status);
        Assert.Equal(T0, m.NextAttemptAt);
        Assert.Equal(0, m.Attempts);
        Assert.NotEqual(Guid.Empty, m.MessageId);
        Assert.False(m.NeedsAttention);
    }

    [Theory]
    [InlineData("", "WO-1")]
    [InlineData("ProductionConfirmation", " ")]
    [InlineData("ProductionConfirmation", "123456789012345678901234567890123456789012345678901")]   // 51 chars
    public void Create_needs_a_type_and_a_short_aggregate_key(string type, string key)
        => Assert.Throws<DomainException>(() => OutboxMessage.Create(type, key, "{}", T0));

    [Fact]
    public void A_failed_publish_counts_and_waits_for_the_backoff()
    {
        var m = Pending();

        m.RecordFailedAttempt("Connection refused", T0, maxAttempts: 10, TimeSpan.FromSeconds(5));
        m.RecordFailedAttempt("Connection refused", T0.AddSeconds(5), maxAttempts: 10, TimeSpan.FromSeconds(10));

        Assert.Equal((OutboxStatus.Pending, 2, T0.AddSeconds(15)), (m.Status, m.Attempts, m.NextAttemptAt));
        Assert.Equal("Connection refused", m.LastError);
    }

    [Fact]
    public void The_last_allowed_failure_gives_up_and_needs_a_person()
    {
        var m = Pending();
        for (var i = 0; i < 9; i++) m.RecordFailedAttempt("down", T0, 10, TimeSpan.FromSeconds(5));
        Assert.Equal(OutboxStatus.Pending, m.Status);

        m.RecordFailedAttempt("down", T0, 10, TimeSpan.FromSeconds(5));

        Assert.Equal((OutboxStatus.Failed, 10), (m.Status, m.Attempts));
        Assert.True(m.NeedsAttention);
        Assert.Throws<DomainException>(() => m.RecordFailedAttempt("down", T0, 10, TimeSpan.Zero));   // the dispatcher must not touch it
        Assert.Throws<DomainException>(() => m.MarkSent(T0));
    }

    [Fact]
    public void A_long_error_is_cut_not_refused()
    {
        var m = Pending();
        m.RecordFailedAttempt(new string('x', 5000), T0, 10, TimeSpan.Zero);
        Assert.Equal(OutboxMessage.ErrorMaxLength, m.LastError!.Length);
    }

    [Fact]
    public void Sent_then_accepted_is_the_end()
    {
        var m = Pending();
        m.MarkSent(T0);
        Assert.Equal((OutboxStatus.Sent, T0), (m.Status, m.SentAt));

        Assert.True(m.Acknowledge(T0.AddSeconds(2)));
        Assert.Equal((OutboxStatus.Acknowledged, T0.AddSeconds(2)), (m.Status, m.AckAt));

        Assert.False(m.Acknowledge(T0.AddSeconds(9)));                     // the ERP answers twice: nothing changes
        Assert.False(m.Reject("PERIOD_CLOSED", "late answer", T0.AddSeconds(9)));   // an old Rejected arrives late
        Assert.Equal((OutboxStatus.Acknowledged, T0.AddSeconds(2)), (m.Status, m.AckAt));
    }

    [Fact]
    public void The_erp_may_answer_before_the_dispatcher_saves_sent()
    {
        var m = Pending();

        Assert.True(m.Acknowledge(T0.AddSeconds(1)));
        m.MarkSent(T0.AddSeconds(2));   // the dispatcher saves after the answer: no error, no change

        Assert.Equal(OutboxStatus.Acknowledged, m.Status);
        Assert.Null(m.SentAt);
    }

    [Fact]
    public void A_rejection_keeps_the_erp_code_and_needs_a_person()
    {
        var m = Rejected();

        Assert.Equal((OutboxStatus.Rejected, "PERIOD_CLOSED"), (m.Status, m.AckCode));
        Assert.True(m.NeedsAttention);
        m.MarkSent(T0.AddSeconds(5));   // late MarkSent does not hide the rejection
        Assert.Equal(OutboxStatus.Rejected, m.Status);
        Assert.Throws<DomainException>(() => Pending().Reject(" ", null, T0));
    }

    [Fact]
    public void Resend_puts_a_rejected_message_back_with_the_same_id()
    {
        var m = Rejected();
        var id = m.MessageId;

        m.Resend("admin", "Period reopened by ERP key user", T0.AddHours(8));

        Assert.Equal((OutboxStatus.Pending, 0, T0.AddHours(8)), (m.Status, m.Attempts, m.NextAttemptAt));
        Assert.Equal(id, m.MessageId);
        Assert.Null(m.AckCode);
        Assert.Equal((ManualAction.Resend, "admin", "Period reopened by ERP key user", T0.AddHours(8)),
            (m.LastManualAction, m.LastManualBy, m.LastManualReason, m.LastManualAt));
    }

    [Fact]
    public void Resend_of_a_failed_message_starts_counting_again()
    {
        var m = Failed();

        m.Resend("admin", "Broker back", T0.AddMinutes(30));
        m.RecordFailedAttempt("down again", T0.AddMinutes(30), maxAttempts: 2, TimeSpan.FromSeconds(5));

        Assert.Equal((OutboxStatus.Pending, 1), (m.Status, m.Attempts));
    }

    public static TheoryData<string> NotNeedingAttention => new() { "Pending", "Sent", "Acknowledged" };

    [Theory]
    [MemberData(nameof(NotNeedingAttention))]
    public void Only_failed_or_rejected_messages_can_be_resent_or_resolved(string state)
    {
        var m = Pending();
        if (state != "Pending") m.MarkSent(T0);
        if (state == "Acknowledged") m.Acknowledge(T0);

        Assert.Throws<DomainException>(() => m.Resend("admin", "x", T0));
        Assert.Throws<DomainException>(() => m.Resolve("admin", "x", T0));
    }

    [Fact]
    public void Resolve_closes_it_by_hand_and_keeps_the_status()
    {
        var m = Failed();

        m.Resolve("admin", "Booked by hand in ERP, doc 4900012345", T0.AddHours(1));

        Assert.Equal(OutboxStatus.Failed, m.Status);
        Assert.Equal(T0.AddHours(1), m.ResolvedAt);
        Assert.False(m.NeedsAttention);
        Assert.Throws<DomainException>(() => m.Resend("admin", "again", T0));    // would book it twice
        Assert.Throws<DomainException>(() => m.Resolve("admin", "again", T0));
    }

    [Theory]
    [InlineData("admin", "")]
    [InlineData("", "reason")]
    public void Manual_actions_need_a_user_and_a_reason_and_change_nothing_when_refused(string by, string reason)
    {
        var m = Rejected();

        Assert.Throws<DomainException>(() => m.Resend(by, reason, T0));
        Assert.Throws<DomainException>(() => m.Resolve(by, reason, T0));

        Assert.Equal(OutboxStatus.Rejected, m.Status);
        Assert.Null(m.ResolvedAt);
        Assert.Null(m.LastManualAction);
    }

    // ---------- InboxMessage ----------

    private static InboxMessage Received(Guid? id = null)
        => InboxMessage.Receive(id ?? Guid.NewGuid(), "ProductionOrderReleased", 1, "MockErp", T0, "{\"erpOrderNo\":\"1000123\"}", T0.AddSeconds(1));

    [Fact]
    public void Receive_needs_an_id()
        => Assert.Throws<DomainException>(() => Received(Guid.Empty));

    [Fact]
    public void A_received_order_is_processed_once()
    {
        var m = Received();
        Assert.Equal((InboxStatus.Received, 1), (m.Status, m.Attempts));

        m.Done("WO-2611-00061", T0.AddSeconds(2));

        Assert.Equal((InboxStatus.Processed, "WO-2611-00061", T0.AddSeconds(2)), (m.Status, m.ResultRef, m.ProcessedAt));
        Assert.Throws<DomainException>(() => m.Done("WO-2", T0));
        Assert.Throws<DomainException>(() => m.Fail("X", "y", T0));
        Assert.Throws<DomainException>(() => m.Reprocess("admin", "x", T0));   // spec step 8: reprocess of Processed -> 422
    }

    [Fact]
    public void A_data_error_is_stored_then_reprocessed_after_the_fix()
    {
        var m = Received();
        m.Fail("ITEM_NOT_FOUND", "Item PCB-B does not exist in the MES.", T0.AddSeconds(2));
        Assert.Equal((InboxStatus.Failed, "ITEM_NOT_FOUND"), (m.Status, m.ErrorCode));

        m.Reprocess("admin", "PCB-B imported", T0.AddHours(1));
        Assert.Equal((InboxStatus.Received, 2), (m.Status, m.Attempts));
        m.Done("WO-2611-00062", T0.AddHours(1));

        Assert.Equal(InboxStatus.Processed, m.Status);
        Assert.Null(m.ErrorCode);   // the error is gone from the row; the audit keeps the reprocess
        Assert.Equal((ManualAction.Reprocess, "admin"), (m.LastManualAction, m.LastManualBy));
        Assert.Equal(T0.AddSeconds(1), m.ReceivedAt);   // first receipt kept
    }

    [Fact]
    public void Fail_without_code_or_text_changes_nothing()
    {
        var m = Received();

        Assert.Throws<DomainException>(() => m.Fail("ITEM_NOT_FOUND", " ", T0));
        Assert.Throws<DomainException>(() => m.Fail("", "text", T0));

        Assert.Equal(InboxStatus.Received, m.Status);
        Assert.Null(m.ErrorCode);
    }

    [Fact]
    public void A_resolved_inbox_message_cannot_be_reprocessed()
    {
        var m = Received();
        m.Fail("ORDER_ALREADY_EXISTS", "WO-2611-00061 already has order 1000123.", T0);

        m.Resolve("admin", "ERP sent the order twice; first one is in production", T0.AddMinutes(5));

        Assert.True(m.IsResolved);
        Assert.Throws<DomainException>(() => m.Reprocess("admin", "x", T0));
        Assert.Throws<DomainException>(() => m.Resolve("admin", "x", T0));
    }

    // ---------- WorkOrder.ExternalRef ----------

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData(" 1000123 ", "1000123")]
    public void A_work_order_keeps_the_erp_order_number(string? given, string? stored)
        => Assert.Equal(stored, WorkOrder.Create("WO-1", 1, 1, 10, T0, T0.AddHours(1), externalRef: given).ExternalRef);

    [Fact]
    public void The_erp_order_number_is_at_most_fifty_characters()
        => Assert.Throws<DomainException>(() => WorkOrder.Create("WO-1", 1, 1, 10, T0, T0.AddHours(1), externalRef: new string('9', 51)));
}
