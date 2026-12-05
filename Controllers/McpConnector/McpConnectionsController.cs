using System.Security.Claims;
using AZOA.WebAPI.Services.McpConnector;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers.McpConnector;

/// <summary>The member's connected MCP clients (account page). First-party login only.</summary>
[ApiController]
[Authorize(Policy = "FirstPartyLogin")]
[EnableRateLimiting("financial")]
public sealed class McpConnectionsController(McpConnectionService connections) : ControllerBase
{
    [HttpGet("connect/account/connectors")]
    public async Task<IActionResult> List(CancellationToken ct)
        => CallerId() is { } userId ? Ok(await connections.ListAsync(userId, ct)) : Unauthorized();

    /// <summary>Disconnect: revokes the grant, its refresh tokens and its live access tokens.</summary>
    [HttpDelete("connect/account/connectors/{grantId}")]
    public async Task<IActionResult> Revoke(string grantId, CancellationToken ct)
    {
        if (CallerId() is not { } userId) return Unauthorized();
        return grantId.Length is > 0 and <= 64 && await connections.RevokeAsync(userId, grantId, ct) ? NoContent() : NotFound();
    }

    private Guid? CallerId()
        => Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var id) ? id : null;
}
