using System.Security.Claims;
using AZOA.WebAPI.Models.DeveloperAccess;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.DeveloperAccess;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// A member's self-serve path to developer access (API keys); see <c>Services/DeveloperAccess/AGENTS.md</c>.
/// First-party login only: an API key or delegated token can neither read nor request it.
/// </summary>
[ApiController]
[Route("api/developer-access")]
[Authorize(Policy = "FirstPartyLogin")]
public sealed class DeveloperAccessController(DeveloperAccessService service) : ControllerBase
{
    /// <summary>The caller's access state and latest request.</summary>
    [HttpGet]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return Caller() is { } userId ? Translate(await service.GetStatusAsync(userId, ct)) : Unauthorized();
    }

    /// <summary>Opens the caller's one request; <c>purpose</c> says what they are building.</summary>
    [HttpPost("requests")]
    [EnableRateLimiting("developer-access")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> RequestAccess([FromBody] DeveloperAccessRequestBody body, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return Caller() is { } userId ? Translate(await service.RequestAsync(userId, body?.Purpose, ct)) : Unauthorized();
    }

    private Guid? Caller()
        => Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var id) && id != Guid.Empty ? id : null;

    private IActionResult Translate<T>(AZOAResult<T> result)
        => !result.IsError ? Ok(result) : StatusCode(DeveloperAccessHttp.Status(result.Code), result);
}

/// <summary>Maps a developer-access result code to its HTTP status, shared by the member and operator controllers.</summary>
internal static class DeveloperAccessHttp
{
    public static int Status(string? code) => code switch
    {
        AzoaErrorCodes.NotFound => StatusCodes.Status404NotFound,
        AzoaErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
        AzoaErrorCodes.InvalidRequest or DeveloperAccessCodes.InvalidPurpose or DeveloperAccessCodes.InvalidReason => StatusCodes.Status400BadRequest,
        DeveloperAccessCodes.Cooldown => StatusCodes.Status429TooManyRequests,
        AzoaErrorCodes.Conflict or DeveloperAccessCodes.AlreadyDeveloper or DeveloperAccessCodes.RequestOpen
            or DeveloperAccessCodes.NotPending or DeveloperAccessCodes.Concurrent => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status503ServiceUnavailable,
    };
}
