using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MiniMes.Client.Core.Api;
using MiniMes.Client.Core.Auth;
using MiniMes.Client.Core.Http;
using MiniMes.Client.Core.Navigation;
using MiniMes.Client.Core.Resources;
using MiniMes.Contracts.Integration;

namespace MiniMes.Client.Core.ViewModels.Integration;

// Classes, not records: WPF keeps the DataGrid's automation peers per item and finds them with Equals. A reloaded
// row equal by value to an old one got the old peer (no cells if that row had been virtualized): the grid looked
// right but UI Automation (screen readers, the step 8 UI run) saw empty rows. One object per load = one peer.
public sealed class InboundRow(InboxMessageDto dto, string received)
{
    public InboxMessageDto Dto { get; } = dto;
    public string Received { get; } = received;
}

public sealed class OutboundRow(OutboxMessageDto dto, string created, string nextTry)
{
    public OutboxMessageDto Dto { get; } = dto;
    public string Created { get; } = created;
    public string NextTry { get; } = nextTry;
}

public sealed class ReconciliationRow(ReconciliationRowDto dto, string completed)
{
    public ReconciliationRowDto Dto { get; } = dto;
    public string Completed { get; } = completed;
}

// Spec M8 2.6 / step 8: what IT MES opens when "the ERP did not get it". Three tabs (what the ERP sent, what the MES
// sends, completed orders the ERP has not booked), the health line on top, the selected message's payload on the
// right, and the three actions with a reason. Buttons follow role and status; the API checks both again (403 / 422).
public partial class InterfaceMonitorViewModel : ObservableObject, ILoadable
{
    public const int InboundTab = 0, OutboundTab = 1, ReconciliationTab = 2;
    public const string DateTimeFormat = "dd/MM HH:mm:ss";

    private readonly IIntegrationApi _api;
    private readonly TimeProvider _time;

    public InterfaceMonitorViewModel(IIntegrationApi api, ITokenStore tokens, TimeProvider time)
    {
        _api = api;
        _time = time;
        IsAdmin = tokens.Session?.Roles.Contains("Admin") == true;
        var today = Local(_time.GetUtcNow().UtcDateTime).Date;
        _fromDate = today.AddDays(-7);
        _toDate = today;
    }

    public bool IsAdmin { get; }

    public IReadOnlyList<string> InboundFilters { get; } =
        [InterfaceMonitorFilters.All, InterfaceMonitorFilters.NeedsAttention, "Processed", "Failed"];
    public IReadOnlyList<string> OutboundFilters { get; } =
        [InterfaceMonitorFilters.All, InterfaceMonitorFilters.NeedsAttention, "Pending", "Sent", "Acknowledged", "Rejected", "Failed"];

    public ObservableCollection<InboundRow> Inbound { get; } = [];
    public ObservableCollection<OutboundRow> Outbound { get; } = [];
    public ObservableCollection<ReconciliationRow> Reconciliation { get; } = [];

    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private string _inboundFilter = InterfaceMonitorFilters.All;
    [ObservableProperty] private string _outboundFilter = InterfaceMonitorFilters.All;
    [ObservableProperty] private string _search = string.Empty;
    [ObservableProperty] private DateTime _fromDate;
    [ObservableProperty] private DateTime _toDate;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private string _infoMessage = string.Empty;

    // ---- health ----
    [ObservableProperty] private string _healthText = string.Empty;
    [ObservableProperty] private bool _isPendingAlert;
    [ObservableProperty] private bool _isBrokerDown;

    // ---- the selected message ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanReprocess), nameof(CanResolve), nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(ReprocessCommand), nameof(ResolveCommand))]
    private InboundRow? _selectedInbound;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResend), nameof(CanResolve), nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(ResendCommand), nameof(ResolveCommand))]
    private OutboundRow? _selectedOutbound;

    [ObservableProperty] private string _detailTitle = string.Empty;
    [ObservableProperty] private string _detailStatus = string.Empty;
    [ObservableProperty] private string _detailError = string.Empty;
    [ObservableProperty] private string _detailManual = string.Empty;
    [ObservableProperty] private string _payload = string.Empty;
    [ObservableProperty] private string _reason = string.Empty;

    public bool HasSelection => CurrentId is not null;

    // Rule I6: only a Failed inbound message, not already handled by hand.
    public bool CanReprocess => IsAdmin && SelectedTab == InboundTab && SelectedInbound?.Dto is { Status: "Failed", IsResolved: false };

    // Failed (gave up) or Rejected (the ERP said no), not handled by hand.
    public bool CanResend => IsAdmin && SelectedTab == OutboundTab && SelectedOutbound?.Dto.NeedsAttention == true;

    public bool CanResolve => CanReprocess || CanResend;

    private Guid? CurrentId => SelectedTab switch
    {
        InboundTab => SelectedInbound?.Dto.MessageId,
        OutboundTab => SelectedOutbound?.Dto.MessageId,
        _ => null,
    };

    public Task LoadAsync() => RefreshAsync();

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(CanReprocess));
        OnPropertyChanged(nameof(CanResend));
        OnPropertyChanged(nameof(CanResolve));
        OnPropertyChanged(nameof(HasSelection));
        ReprocessCommand.NotifyCanExecuteChanged();
        ResendCommand.NotifyCanExecuteChanged();
        ResolveCommand.NotifyCanExecuteChanged();
        ClearDetail();
        _ = RefreshAsync();
    }

    partial void OnInboundFilterChanged(string value) => _ = RefreshAsync();

    partial void OnOutboundFilterChanged(string value) => _ = RefreshAsync();

    partial void OnSelectedInboundChanged(InboundRow? value)
    {
        if (value is null) return;
        var d = value.Dto;
        _ = ShowAsync(d.MessageId, $"{d.MessageType} · {d.ErpOrderNo}", d.Status + (d.IsResolved ? " · " + Strings.Integration_Resolved : string.Empty),
            d.ErrorCode is null ? string.Empty : $"{d.ErrorText}", Manual(d.LastManualAction, d.LastManualBy, d.LastManualReason, d.LastManualAt));
    }

    partial void OnSelectedOutboundChanged(OutboundRow? value)
    {
        if (value is null) return;
        var d = value.Dto;
        var error = d.AckCode is not null ? $"{d.AckCode}: {d.AckText}" : d.LastError ?? string.Empty;
        _ = ShowAsync(d.MessageId, $"{d.MessageType} · {d.AggregateKey}",
            string.Format(CultureInfo.CurrentCulture, Strings.Integration_OutboundStatus, d.Status, d.Attempts) + (d.IsResolved ? " · " + Strings.Integration_Resolved : string.Empty),
            error, Manual(d.LastManualAction, d.LastManualBy, d.LastManualReason, d.LastManualAt));
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            await RefreshHealthAsync();
            switch (SelectedTab)
            {
                case InboundTab:
                    var inbound = await _api.GetInboxAsync(InboundFilter, Search);
                    Inbound.Clear();
                    foreach (var m in inbound) Inbound.Add(new InboundRow(m, Format(m.ReceivedAt)));
                    break;
                case OutboundTab:
                    var outbound = await _api.GetOutboxAsync(OutboundFilter, Search);
                    Outbound.Clear();
                    foreach (var m in outbound)
                        Outbound.Add(new OutboundRow(m, Format(m.CreatedAt), m.Status == "Pending" ? Format(m.NextAttemptAt) : string.Empty));
                    break;
                default:
                    var rows = await _api.GetReconciliationAsync(Utc(FromDate.Date), Utc(ToDate.Date.AddDays(1)));
                    Reconciliation.Clear();
                    foreach (var r in rows) Reconciliation.Add(new ReconciliationRow(r, r.CompletedAt is { } c ? Format(c) : string.Empty));
                    InfoMessage = rows.Count == 0 ? Strings.Integration_Reconciled : string.Empty;
                    break;
            }
            ErrorMessage = string.Empty;
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private async Task RefreshHealthAsync()
    {
        var h = await _api.GetHealthAsync();
        var broker = h.BrokerConnected switch
        {
            null => Strings.Integration_InterfaceOff,
            true => Strings.Integration_BrokerUp,
            false => Strings.Integration_BrokerDown,
        };
        var oldest = h.OldestPendingMinutes is { } m ? string.Format(CultureInfo.CurrentCulture, Strings.Integration_OldestPending, m) : string.Empty;
        HealthText = string.Format(CultureInfo.CurrentCulture, Strings.Integration_Health, broker, h.OutboxPending, h.OutboxFailed,
            h.OutboxRejected, h.InboxFailed) + oldest;
        IsPendingAlert = h.PendingAlert;
        IsBrokerDown = h.BrokerConnected == false;
    }

    [RelayCommand(CanExecute = nameof(CanReprocess))]
    private Task ReprocessAsync() => ActAsync(id => _api.ReprocessAsync(id, Reason.Trim()), Strings.Integration_Reprocessed);

    [RelayCommand(CanExecute = nameof(CanResend))]
    private Task ResendAsync() => ActAsync(id => _api.ResendAsync(id, Reason.Trim()), Strings.Integration_Resent);

    [RelayCommand(CanExecute = nameof(CanResolve))]
    private Task ResolveAsync() => ActAsync(id => _api.ResolveAsync(id, Reason.Trim()), Strings.Integration_ResolvedDone);

    private async Task ActAsync(Func<Guid, Task> action, string done)
    {
        if (CurrentId is not { } id) return;
        if (string.IsNullOrWhiteSpace(Reason))
        {
            ErrorMessage = Strings.Integration_ReasonRequired;   // rule I14; the API says 400 as well
            return;
        }
        try
        {
            await action(id);
            Reason = string.Empty;
            await RefreshAsync();
            InfoMessage = done;
            Reselect(id);
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    // After an action the row is reloaded: show the same message with its new status.
    private void Reselect(Guid id)
    {
        if (SelectedTab == InboundTab) SelectedInbound = Inbound.FirstOrDefault(r => r.Dto.MessageId == id);
        else SelectedOutbound = Outbound.FirstOrDefault(r => r.Dto.MessageId == id);
        if (CurrentId is null) ClearDetail();   // filtered out (no longer needs attention)
    }

    private async Task ShowAsync(Guid id, string title, string status, string error, string manual)
    {
        (DetailTitle, DetailStatus, DetailError, DetailManual) = (title, status, error, manual);
        try
        {
            Payload = (await _api.GetPayloadAsync(id)).PayloadJson;
        }
        catch (ApiException ex)
        {
            Payload = string.Empty;
            ErrorMessage = ex.Message;
        }
    }

    private void ClearDetail()
    {
        SelectedInbound = null;
        SelectedOutbound = null;
        (DetailTitle, DetailStatus, DetailError, DetailManual, Payload) = (string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
    }

    private string Manual(string? action, string? by, string? reason, DateTime? at)
        => action is null ? string.Empty
            : string.Format(CultureInfo.CurrentCulture, Strings.Integration_LastManual, action, by, at is { } t ? Format(t) : string.Empty, reason);

    private DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _time.LocalTimeZone);

    private DateTime Utc(DateTime local) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), _time.LocalTimeZone);

    private string Format(DateTime utc) => Local(utc).ToString(DateTimeFormat, CultureInfo.InvariantCulture);
}
