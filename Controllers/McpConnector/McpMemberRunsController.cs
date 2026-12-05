using System.Security.Claims;
using AZOA.WebAPI.Services.McpConnector;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers.McpConnector;

/// <summary>
/// The member completes, on the node, what an assistant-started run cannot: parked member steps and the one-time start of a
/// workflow another member published. FirstPartyLogin only, so a connector token (or API key) can never reach it.
/// </summary>
[ApiController]
[Route("api/connector")]
[Authorize(Policy = "FirstPartyLogin")]
[EnableRateLimiting("financial")]
public sealed class McpMemberRunsController(McpMemberRunService runs) : ControllerBase
{
    [HttpGet("runs/{runId:guid}")]
    public async Task<IActionResult> Run(Guid runId, CancellationToken ct)
        => CallerId() is { } userId && await runs.GetRunAsync(userId, runId, ct) is { } view ? Ok(view) : NotFound();

    [HttpPost("runs/{runId:guid}/steps/{executionId:guid}/complete")]
    public async Task<IActionResult> Complete(Guid runId, Guid executionId, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        var result = await runs.CompleteStepAsync(userId, runId, executionId, User, ct);
        return result.IsError ? BadRequest(result) : Ok(result);
    }

    [HttpPost("runs/{runId:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid runId, CancellationToken ct)
        => CallerId() is { } userId && await runs.CancelRunAsync(userId, runId, ct) ? NoContent() : NotFound();

    [HttpGet("confirmations/{confirmationId}")]
    public async Task<IActionResult> Confirmation(string confirmationId, CancellationToken ct)
        => CallerId() is { } userId && await runs.GetConfirmationAsync(userId, confirmationId, ct) is { } view ? Ok(view) : NotFound();

    [HttpPost("confirmations/{confirmationId}/confirm")]
    public async Task<IActionResult> Confirm(string confirmationId, CancellationToken ct)
        => CallerId() is { } userId && await runs.DecideAsync(userId, confirmationId, true, ct) ? NoContent() : NotFound();

    [HttpPost("confirmations/{confirmationId}/decline")]
    public async Task<IActionResult> Decline(string confirmationId, CancellationToken ct)
        => CallerId() is { } userId && await runs.DecideAsync(userId, confirmationId, false, ct) ? NoContent() : NotFound();

    private Guid? CallerId()
        => Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var id) ? id : null;
}
