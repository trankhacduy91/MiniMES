using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MiniMes.Application.Integration;
using MiniMes.Contracts.Integration;
using MiniMes.Domain.Users;

namespace MiniMes.Api.Controllers;

// M8 step 8: the Interface Monitor (spec 2.6). Planners and supervisors may look (an order missing in the MES is
// their question too); only Admin (IT MES) acts on messages, with a reason (rule I14).
[ApiController]
[Route("api/integration")]
public class IntegrationController(ISender sender) : ControllerBase
{
    private const string Readers = $"{nameof(Role.Admin)},{nameof(Role.Planner)},{nameof(Role.Supervisor)}";
    private const string Actors = nameof(Role.Admin);

    [Authorize(Roles = Readers)]
    [HttpGet("health")]
    public Task<IntegrationHealthDto> Health(CancellationToken ct) => sender.Send(new GetIntegrationHealthQuery(), ct);

    [Authorize(Roles = Readers)]
    [HttpGet("inbox")]
    public Task<IReadOnlyList<InboxMessageDto>> Inbox([FromQuery] string? status, [FromQuery] string? search, CancellationToken ct)
        => sender.Send(new GetInboxMessagesQuery(status, search), ct);

    [Authorize(Roles = Readers)]
    [HttpGet("outbox")]
    public Task<IReadOnlyList<OutboxMessageDto>> Outbox([FromQuery] string? status, [FromQuery] string? search, CancellationToken ct)
        => sender.Send(new GetOutboxMessagesQuery(status, search), ct);

    [Authorize(Roles = Readers)]
    [HttpGet("messages/{messageId:guid}")]
    public Task<InterfaceMessagePayloadDto> Payload(Guid messageId, CancellationToken ct)
        => sender.Send(new GetInterfaceMessagePayloadQuery(messageId), ct);

    [Authorize(Roles = Readers)]
    [HttpGet("reconciliation")]
    public Task<IReadOnlyList<ReconciliationRowDto>> Reconciliation([FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct)
        => sender.Send(new GetReconciliationQuery(from, to), ct);

    [Authorize(Roles = Actors)]
    [HttpPost("inbox/{messageId:guid}/reprocess")]
    public Task<InboxMessageDto> Reprocess(Guid messageId, InterfaceActionRequest r, CancellationToken ct)
        => sender.Send(new ReprocessInboxMessageCommand(messageId, r.Reason), ct);

    [Authorize(Roles = Actors)]
    [HttpPost("outbox/{messageId:guid}/resend")]
    public Task<OutboxMessageDto> Resend(Guid messageId, InterfaceActionRequest r, CancellationToken ct)
        => sender.Send(new ResendOutboxMessageCommand(messageId, r.Reason), ct);

    [Authorize(Roles = Actors)]
    [HttpPost("messages/{messageId:guid}/resolve")]
    public async Task<IActionResult> Resolve(Guid messageId, InterfaceActionRequest r, CancellationToken ct)
    {
        await sender.Send(new ResolveInterfaceMessageCommand(messageId, r.Reason), ct);
        return NoContent();
    }
}
