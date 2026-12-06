using System.Security.Claims;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Services.Actions.Approvals;
using AZOA.WebAPI.Services.Actions.Workflow;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// The member's "Action required" surface: parked member steps, start confirmations, D3 pre-authorisations, and the owner's
/// run grants. FirstPartyLogin only, so connector tokens, API keys, DevKit keys and relying-party tokens never reach it.
/// Reads (GET) use the ordinary per-identity limit so a polling page is not throttled; every write keeps <c>financial</c>.
/// See Services/Actions/Approvals/AGENTS.md.
/// </summary>
[ApiController]
[Route("api/approvals")]
[Authorize(Policy = "FirstPartyLogin")]
public sealed class MemberApprovalsController(MemberApprovalGate gate, WorkflowStartConfirmations confirmations, WorkflowAccessGrants grants,
    IActionStore actions) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Pending(CancellationToken ct)
        => CallerId() is { } userId ? Ok(await gate.ListPendingAsync(userId, ct)) : Unauthorized();

    [HttpGet("runs/{runId:guid}")]
    public async Task<IActionResult> Run(Guid runId, CancellationToken ct)
        => CallerId() is { } userId && await gate.GetRunAsync(userId, runId, ct) is { } view ? Ok(view) : NotFound();

    [HttpPost("runs/{runId:guid}/steps/{executionId:guid}/approve"), EnableRateLimiting("financial")]
    public async Task<IActionResult> Approve(Guid runId, Guid executionId, [FromBody] MemberApprovalBody body, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        var result = await gate.ApproveAsync(userId, runId, executionId, body ?? new MemberApprovalBody(null), User, ct);
        return result.IsError ? BadRequest(result) : Ok(result);
    }

    [HttpPost("runs/{runId:guid}/steps/{executionId:guid}/device-request"), EnableRateLimiting("financial")]
    public async Task<IActionResult> DeviceRequest(Guid runId, Guid executionId, [FromBody] MemberApprovalBody body, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        var result = await gate.RequestDeviceApprovalAsync(userId, runId, executionId, body?.Digest, ct);
        return result.IsError ? BadRequest(result) : Ok(result.Result);
    }

    /// <summary>204 stopped (nothing ran), 200 with a message when a step had already run concurrently, 409 already ended, 404 not yours.</summary>
    [HttpPost("runs/{runId:guid}/stop"), EnableRateLimiting("financial")]
    public async Task<IActionResult> Stop(Guid runId, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        var result = await gate.StopRunAsync(userId, runId, ct);
        return result.Outcome switch
        {
            MemberStopOutcome.Stopped when result.StepsAlreadyRan => Ok(new
            {
                code = Models.Actions.ActionRunCodes.StoppedAfterStepsRan, message = result.Message, stepsAlreadyRan = true,
                steps = (result.Steps ?? []).Select(step => new { nodeId = step.NodeId, kind = step.Kind, name = step.Name }),
            }),
            MemberStopOutcome.Stopped => NoContent(),
            MemberStopOutcome.NotStoppable => Conflict(new { message = result.Message }),
            _ => NotFound(),
        };
    }

    [HttpGet("start/{confirmationId}")]
    public async Task<IActionResult> Confirmation(string confirmationId, CancellationToken ct)
        => CallerId() is { } userId && await confirmations.GetAsync(userId, confirmationId, ct) is { } view ? Ok(view) : NotFound();

    [HttpPost("start/{confirmationId}/confirm"), EnableRateLimiting("financial")]
    public async Task<IActionResult> Confirm(string confirmationId, [FromBody] RunConfirmationBody? body, CancellationToken ct)
        => CallerId() is { } userId && await confirmations.DecideAsync(userId, confirmationId, true, body?.Always == true, ct) ? NoContent() : NotFound();

    [HttpPost("start/{confirmationId}/decline"), EnableRateLimiting("financial")]
    public async Task<IActionResult> Decline(string confirmationId, CancellationToken ct)
        => CallerId() is { } userId && await confirmations.DecideAsync(userId, confirmationId, false, false, ct) ? NoContent() : NotFound();

    [HttpGet("preauthorisations")]
    public async Task<IActionResult> Preauthorisations(CancellationToken ct)
        => CallerId() is { } userId ? Ok(await gate.ListPreauthorisationsAsync(userId, ct)) : Unauthorized();

    [HttpDelete("preauthorisations/{id}"), EnableRateLimiting("financial")]
    public async Task<IActionResult> RevokePreauthorisation(string id, CancellationToken ct)
        => CallerId() is { } userId && id.Length <= 64 && await gate.RevokePreauthorisationAsync(userId, id, ct) ? NoContent() : NotFound();

    /// <summary>The owner's view of who may run their workflow (legacy grants included as unstored rows).</summary>
    [HttpGet("workflows/{actionId:guid}/run-grants")]
    public async Task<IActionResult> RunGrants(Guid actionId, CancellationToken ct)
        => CallerId() is { } userId && await OwnedAsync(actionId, userId) is { } action ? Ok(await grants.ListAsync(action, ct)) : NotFound();

    /// <summary>The owner grants or revokes run access for <c>any-member</c> or <c>member:&lt;id&gt;</c>; in-flight runs continue.</summary>
    [HttpPut("workflows/{actionId:guid}/run-grants"), EnableRateLimiting("financial")]
    public async Task<IActionResult> SetRunGrant(Guid actionId, [FromBody] RunGrantBody body, CancellationToken ct)
    {
        if (CallerId() is not { } userId || await OwnedAsync(actionId, userId) is not { } action) return NotFound();
        return await grants.SetAsync(action, userId, body?.Subject ?? string.Empty, body?.Live == true, ct) is { } refused
            ? BadRequest(new { message = refused }) : NoContent();
    }

    private async Task<Models.Actions.ActionDefinition?> OwnedAsync(Guid actionId, Guid userId)
        => (await actions.GetActionAsync(actionId)).Result is { } action && action.UserId == userId ? action : null;

    private Guid? CallerId()
        => Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var id) ? id : null;
}

/// <summary><c>Always</c>: allow this version for this connection for 30 days instead of this run only.</summary>
public sealed record RunConfirmationBody(bool Always);

/// <summary>Grant (<c>Live = true</c>) or revoke run access for a subject.</summary>
public sealed record RunGrantBody(string? Subject, bool Live);
