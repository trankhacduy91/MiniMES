using System.Globalization;
using MiniMes.Client.Core.Http;
using MiniMes.Contracts.Integration;

namespace MiniMes.Client.Core.Api;

// M8 step 8: the Interface Monitor (Admin acts; Planner and Supervisor read).
public interface IIntegrationApi
{
    Task<IntegrationHealthDto> GetHealthAsync(CancellationToken ct = default);
    Task<IReadOnlyList<InboxMessageDto>> GetInboxAsync(string? status, string? search, CancellationToken ct = default);
    Task<IReadOnlyList<OutboxMessageDto>> GetOutboxAsync(string? status, string? search, CancellationToken ct = default);
    Task<InterfaceMessagePayloadDto> GetPayloadAsync(Guid messageId, CancellationToken ct = default);
    Task<IReadOnlyList<ReconciliationRowDto>> GetReconciliationAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);
    Task<InboxMessageDto> ReprocessAsync(Guid messageId, string reason, CancellationToken ct = default);
    Task<OutboxMessageDto> ResendAsync(Guid messageId, string reason, CancellationToken ct = default);
    Task ResolveAsync(Guid messageId, string reason, CancellationToken ct = default);
}

public sealed class IntegrationApi(ApiClient api) : IIntegrationApi
{
    private const string Base = "api/integration";

    public Task<IntegrationHealthDto> GetHealthAsync(CancellationToken ct = default) => api.GetAsync<IntegrationHealthDto>($"{Base}/health", ct);

    public Task<IReadOnlyList<InboxMessageDto>> GetInboxAsync(string? status, string? search, CancellationToken ct = default)
        => api.GetAsync<IReadOnlyList<InboxMessageDto>>($"{Base}/inbox{Query(status, search)}", ct);

    public Task<IReadOnlyList<OutboxMessageDto>> GetOutboxAsync(string? status, string? search, CancellationToken ct = default)
        => api.GetAsync<IReadOnlyList<OutboxMessageDto>>($"{Base}/outbox{Query(status, search)}", ct);

    public Task<InterfaceMessagePayloadDto> GetPayloadAsync(Guid messageId, CancellationToken ct = default)
        => api.GetAsync<InterfaceMessagePayloadDto>($"{Base}/messages/{messageId}", ct);

    public Task<IReadOnlyList<ReconciliationRowDto>> GetReconciliationAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
        => api.GetAsync<IReadOnlyList<ReconciliationRowDto>>(
            $"{Base}/reconciliation?from={Uri.EscapeDataString(Iso(fromUtc))}&to={Uri.EscapeDataString(Iso(toUtc))}", ct);

    public Task<InboxMessageDto> ReprocessAsync(Guid messageId, string reason, CancellationToken ct = default)
        => api.PostAsync<InterfaceActionRequest, InboxMessageDto>($"{Base}/inbox/{messageId}/reprocess", new(reason), ct);

    public Task<OutboxMessageDto> ResendAsync(Guid messageId, string reason, CancellationToken ct = default)
        => api.PostAsync<InterfaceActionRequest, OutboxMessageDto>($"{Base}/outbox/{messageId}/resend", new(reason), ct);

    public Task ResolveAsync(Guid messageId, string reason, CancellationToken ct = default)
        => api.PostAsync($"{Base}/messages/{messageId}/resolve", new InterfaceActionRequest(reason), ct);

    private static string Query(string? status, string? search)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(status)) parts.Add($"status={Uri.EscapeDataString(status)}");
        if (!string.IsNullOrWhiteSpace(search)) parts.Add($"search={Uri.EscapeDataString(search.Trim())}");
        return parts.Count == 0 ? string.Empty : "?" + string.Join('&', parts);
    }

    private static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
}
