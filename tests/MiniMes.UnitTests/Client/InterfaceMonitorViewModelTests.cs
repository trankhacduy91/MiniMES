using System.Net;
using Microsoft.Extensions.Time.Testing;
using MiniMes.Client.Core.Api;
using MiniMes.Client.Core.Auth;
using MiniMes.Client.Core.Http;
using MiniMes.Client.Core.Resources;
using MiniMes.Client.Core.ViewModels.Integration;
using MiniMes.Contracts.Auth;
using MiniMes.Contracts.Integration;

namespace MiniMes.UnitTests.Client;

internal sealed class FakeIntegrationApi : IIntegrationApi
{
    public List<string> Calls { get; } = [];
    public List<InboxMessageDto> Inbox { get; } = [];
    public List<OutboxMessageDto> Outbox { get; } = [];
    public List<ReconciliationRowDto> Reconciliation { get; } = [];
    public IntegrationHealthDto Health { get; set; } = new(true, true, 2, 0, 1, 1, null, 3, false);
    public ApiException? FailNextAction { get; set; }

    public static InboxMessageDto In(Guid id, string status, string? error = null, bool resolved = false) => new(
        id, "ProductionOrderReleased", "MockErp", "1000124", new DateTime(2026, 11, 26, 0, 31, 0, DateTimeKind.Utc), status,
        error, error is null ? null : $"{error}: Item PCB-B does not exist in the MES.", 1, null, status == "Processed" ? "WO-2611-00061" : null,
        resolved, null, null, null, null);

    public static OutboxMessageDto Out(Guid id, string status, bool attention) => new(
        7, id, "ProductionConfirmation", "WO-2611-00061", new DateTime(2026, 11, 26, 8, 40, 0, DateTimeKind.Utc), status, 0,
        new DateTime(2026, 11, 26, 8, 40, 5, DateTimeKind.Utc), null, null, null, status == "Rejected" ? "PERIOD_CLOSED" : null,
        status == "Rejected" ? "The posting period is closed." : null, false, attention, null, null, null, null);

    public Task<IntegrationHealthDto> GetHealthAsync(CancellationToken ct = default) => Task.FromResult(Health);

    public Task<IReadOnlyList<InboxMessageDto>> GetInboxAsync(string? status, string? search, CancellationToken ct = default)
    {
        Calls.Add($"inbox {status} {search}");
        return Task.FromResult<IReadOnlyList<InboxMessageDto>>(Inbox.ToList());
    }

    public Task<IReadOnlyList<OutboxMessageDto>> GetOutboxAsync(string? status, string? search, CancellationToken ct = default)
    {
        Calls.Add($"outbox {status} {search}");
        return Task.FromResult<IReadOnlyList<OutboxMessageDto>>(Outbox.ToList());
    }

    public Task<InterfaceMessagePayloadDto> GetPayloadAsync(Guid messageId, CancellationToken ct = default)
        => Task.FromResult(new InterfaceMessagePayloadDto(messageId, "Inbound", "ProductionOrderReleased", "{\n  \"erpOrderNo\": \"1000124\"\n}"));

    public Task<IReadOnlyList<ReconciliationRowDto>> GetReconciliationAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        Calls.Add($"reconciliation {fromUtc:yyyy-MM-ddTHH:mm} {toUtc:yyyy-MM-ddTHH:mm}");
        return Task.FromResult<IReadOnlyList<ReconciliationRowDto>>(Reconciliation.ToList());
    }

    public Task<InboxMessageDto> ReprocessAsync(Guid messageId, string reason, CancellationToken ct = default)
    {
        Act($"reprocess {messageId} {reason}");
        var i = Inbox.FindIndex(m => m.MessageId == messageId);
        Inbox[i] = Inbox[i] with { Status = "Processed", ErrorCode = null, Attempts = 2, LastManualAction = "Reprocess", LastManualBy = "admin", LastManualReason = reason };
        return Task.FromResult(Inbox[i]);
    }

    public Task<OutboxMessageDto> ResendAsync(Guid messageId, string reason, CancellationToken ct = default)
    {
        Act($"resend {messageId} {reason}");
        var i = Outbox.FindIndex(m => m.MessageId == messageId);
        Outbox[i] = Outbox[i] with { Status = "Pending", AckCode = null, NeedsAttention = false };
        return Task.FromResult(Outbox[i]);
    }

    public Task ResolveAsync(Guid messageId, string reason, CancellationToken ct = default)
    {
        Act($"resolve {messageId} {reason}");
        return Task.CompletedTask;
    }

    private void Act(string call)
    {
        if (FailNextAction is { } ex)
        {
            FailNextAction = null;
            throw ex;
        }
        Calls.Add(call);
    }
}

// Spec M8 step 8: the Interface Monitor screen without WPF.
public class InterfaceMonitorViewModelTests
{
    private readonly FakeIntegrationApi _api = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 26, 2, 0, 0, TimeSpan.Zero));
    private static readonly Guid Failed = Guid.Parse("00000000-0000-4000-8000-0000000000f1");
    private static readonly Guid Processed = Guid.Parse("00000000-0000-4000-8000-0000000000a1");
    private static readonly Guid Rejected = Guid.Parse("00000000-0000-4000-8000-0000000000e1");
    private static readonly Guid Pending = Guid.Parse("00000000-0000-4000-8000-0000000000b1");

    public InterfaceMonitorViewModelTests()
    {
        _time.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"));
        _api.Inbox.AddRange([FakeIntegrationApi.In(Processed, "Processed"), FakeIntegrationApi.In(Failed, "Failed", "ITEM_NOT_FOUND")]);
        _api.Outbox.AddRange([FakeIntegrationApi.Out(Rejected, "Rejected", true), FakeIntegrationApi.Out(Pending, "Pending", false)]);
    }

    private async Task<InterfaceMonitorViewModel> VmAsync(string role = "Admin")
    {
        var tokens = new TokenStore();
        tokens.Set(new LoginResponse("t", DateTime.UtcNow.AddHours(1), "u", "u", [role], null));
        var vm = new InterfaceMonitorViewModel(_api, tokens, _time);
        await vm.LoadAsync();
        return vm;
    }

    private static async Task SelectAsync(InterfaceMonitorViewModel vm, Guid id)
    {
        if (vm.SelectedTab == InterfaceMonitorViewModel.InboundTab) vm.SelectedInbound = vm.Inbound.Single(r => r.Dto.MessageId == id);
        else vm.SelectedOutbound = vm.Outbound.Single(r => r.Dto.MessageId == id);
        await Task.Yield();
    }

    [Fact]
    public async Task Opens_on_the_inbound_tab_with_the_health_line_and_plant_time()
    {
        var vm = await VmAsync();

        Assert.Equal(["inbox All "], _api.Calls);
        Assert.Equal(2, vm.Inbound.Count);
        Assert.Equal("26/11 07:31:00", vm.Inbound[0].Received);   // UTC 00:31 shown in plant time (UTC+7)
        Assert.Contains(Strings.Integration_BrokerUp, vm.HealthText);
        Assert.Contains("Pending 2", vm.HealthText);
        Assert.Contains("3 min", vm.HealthText);
        Assert.False(vm.IsPendingAlert);
    }

    [Fact]
    public async Task Health_turns_red_when_the_broker_is_away_and_orange_when_messages_wait_too_long()
    {
        _api.Health = new(true, false, 5, 0, 0, 0, null, 42, true);

        var vm = await VmAsync();

        Assert.True(vm.IsBrokerDown);
        Assert.True(vm.IsPendingAlert);
        Assert.Contains(Strings.Integration_BrokerDown, vm.HealthText);
    }

    [Fact]
    public async Task Filter_search_and_tab_change_reload_from_the_api()
    {
        var vm = await VmAsync();

        vm.Search = "1000124";
        vm.InboundFilter = "NeedsAttention";
        vm.SelectedTab = InterfaceMonitorViewModel.OutboundTab;
        await Task.Yield();

        Assert.Equal(["inbox All ", "inbox NeedsAttention 1000124", "outbox All 1000124"], _api.Calls);
        Assert.Equal(2, vm.Outbound.Count);
        Assert.Equal(string.Empty, vm.Outbound.Single(r => r.Dto.Status == "Rejected").NextTry);   // only Pending shows the next try
        Assert.Equal("26/11 15:40:05", vm.Outbound.Single(r => r.Dto.Status == "Pending").NextTry);
    }

    [Fact]
    public async Task Selecting_a_failed_order_shows_why_and_its_payload_and_allows_reprocess()
    {
        var vm = await VmAsync();

        await SelectAsync(vm, Failed);

        Assert.Equal("ProductionOrderReleased · 1000124", vm.DetailTitle);
        Assert.Equal("ITEM_NOT_FOUND: Item PCB-B does not exist in the MES.", vm.DetailError);
        Assert.Contains("\"erpOrderNo\": \"1000124\"", vm.Payload);
        Assert.True(vm.CanReprocess);
        Assert.True(vm.CanResolve);
        Assert.False(vm.CanResend);   // an outbound action on the inbound tab

        await SelectAsync(vm, Processed);
        Assert.False(vm.CanReprocess);
        Assert.False(vm.CanResolve);
    }

    [Theory]
    [InlineData("Planner")]
    [InlineData("Supervisor")]
    public async Task Readers_see_everything_but_act_on_nothing(string role)
    {
        var vm = await VmAsync(role);

        await SelectAsync(vm, Failed);

        Assert.False(vm.IsAdmin);
        Assert.False(vm.CanReprocess);
        Assert.False(vm.ReprocessCommand.CanExecute(null));
        Assert.False(vm.ResolveCommand.CanExecute(null));
        Assert.NotEmpty(vm.Payload);
    }

    [Fact]
    public async Task An_action_needs_a_reason_before_it_calls_the_api()
    {
        var vm = await VmAsync();
        await SelectAsync(vm, Failed);

        await vm.ReprocessCommand.ExecuteAsync(null);

        Assert.Equal(Strings.Integration_ReasonRequired, vm.ErrorMessage);
        Assert.DoesNotContain(_api.Calls, c => c.StartsWith("reprocess", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reprocess_sends_the_reason_and_shows_the_new_status()
    {
        var vm = await VmAsync();
        await SelectAsync(vm, Failed);
        vm.Reason = "  PCB-B imported  ";

        await vm.ReprocessCommand.ExecuteAsync(null);

        Assert.Contains($"reprocess {Failed} PCB-B imported", _api.Calls);
        Assert.Equal((Strings.Integration_Reprocessed, string.Empty, string.Empty), (vm.InfoMessage, vm.Reason, vm.ErrorMessage));
        Assert.Equal("Processed", vm.SelectedInbound!.Dto.Status);   // the same message, reloaded
        Assert.Contains("Reprocess by admin", vm.DetailManual);
        Assert.False(vm.CanReprocess);
    }

    [Fact]
    public async Task Resend_a_rejected_confirmation_from_the_outbound_tab()
    {
        var vm = await VmAsync();
        vm.SelectedTab = InterfaceMonitorViewModel.OutboundTab;
        await Task.Yield();
        await SelectAsync(vm, Rejected);
        Assert.Equal("PERIOD_CLOSED: The posting period is closed.", vm.DetailError);
        Assert.True(vm.CanResend);
        Assert.False(vm.CanReprocess);
        vm.Reason = "Period reopened";

        await vm.ResendCommand.ExecuteAsync(null);

        Assert.Contains($"resend {Rejected} Period reopened", _api.Calls);
        Assert.Equal("Pending", vm.SelectedOutbound!.Dto.Status);
        Assert.False(vm.CanResend);

        await SelectAsync(vm, Pending);
        Assert.False(vm.ResendCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_refused_action_shows_the_api_message_and_keeps_the_reason()
    {
        var vm = await VmAsync();
        await SelectAsync(vm, Failed);
        vm.Reason = "Try";
        _api.FailNextAction = new ApiException(HttpStatusCode.UnprocessableEntity, "Message is Processed; only a Failed message can be reprocessed.");

        await vm.ResolveCommand.ExecuteAsync(null);

        Assert.StartsWith("Message is Processed", vm.ErrorMessage);
        Assert.Equal("Try", vm.Reason);
    }

    [Fact]
    public async Task Reconciliation_asks_for_whole_plant_days_and_says_when_all_is_booked()
    {
        var vm = await VmAsync();
        vm.FromDate = new DateTime(2026, 11, 20);
        vm.ToDate = new DateTime(2026, 11, 26);

        vm.SelectedTab = InterfaceMonitorViewModel.ReconciliationTab;
        await Task.Yield();

        // 20/11 00:00 to 27/11 00:00 plant time = 19/11 17:00 to 26/11 17:00 UTC
        Assert.Equal("reconciliation 2026-11-19T17:00 2026-11-26T17:00", _api.Calls[^1]);
        Assert.Equal(Strings.Integration_Reconciled, vm.InfoMessage);
        Assert.False(vm.HasSelection);

        _api.Reconciliation.Add(new ReconciliationRowDto("WO-2611-00201", "1000003", "Completed",
            new DateTime(2026, 11, 26, 0, 53, 0, DateTimeKind.Utc), 0, "Rejected", "PERIOD_CLOSED", "Rejected"));
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("26/11 07:53:00", Assert.Single(vm.Reconciliation).Completed);
        Assert.Equal(string.Empty, vm.InfoMessage);
    }
}
