using System.Net.Sockets;
using System.Security.Claims;
using AZOA.WebAPI.Models.DeveloperAccess;
using AZOA.WebAPI.Models.DevKit;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.DevKit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// Device-style login for developer tools: the tool starts a pairing, the member types its code on a signed-in page and approves,
/// and the tool redeems a short-lived DevKit key once. See <c>Services/DevKit/AGENTS.md</c>. No class-level policy: each route names its own.
/// </summary>
[ApiController]
[Route("api/devkit")]
public sealed class DevKitController(DevKitPairingService service) : ControllerBase
{
    public const string RateLimitPolicy = "devkit-pairing";

    /// <summary>A tool starts a pairing. Anonymous and rate limited per address.</summary>
    [HttpPost("pairings")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicy)]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Start([FromBody] DevKitPairingStartBody body, CancellationToken ct)
        => Translate(await service.StartAsync(body, RequesterHint(HttpContext), ct));

    /// <summary>A signed-in member looks up what a typed code would allow.</summary>
    [HttpGet("pairings/lookup")]
    [Authorize(Policy = "FirstPartyLogin")]
    public async Task<IActionResult> Lookup([FromQuery] string? code, CancellationToken ct)
        => MemberId() is { } memberId ? Translate(await service.LookupAsync(memberId, code, ct)) : Unauthorized();

    /// <summary>A signed-in member with developer access approves the pairing whose code they typed.</summary>
    [HttpPost("pairings/approve")]
    [Authorize(Policy = "FirstPartyLogin")]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Approve([FromBody] DevKitCodeBody body, CancellationToken ct)
        => MemberId() is { } memberId ? Translate(await service.ApproveAsync(memberId, body?.Code, ct)) : Unauthorized();

    /// <summary>A signed-in member refuses the pairing whose code they typed.</summary>
    [HttpPost("pairings/deny")]
    [Authorize(Policy = "FirstPartyLogin")]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Deny([FromBody] DevKitCodeBody body, CancellationToken ct)
        => MemberId() is { } memberId ? Translate(await service.DenyAsync(memberId, body?.Code, ct)) : Unauthorized();

    /// <summary>The tool polls with its verifier; the key is returned exactly once.</summary>
    [HttpPost("pairings/{pairingId}/token")]
    [AllowAnonymous]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Token(string pairingId, [FromBody] DevKitTokenBody body, CancellationToken ct)
        => Translate(await service.RedeemAsync(pairingId, body?.CodeVerifier, ct));

    /// <summary>Who the calling DevKit key is.</summary>
    [HttpGet("whoami")]
    [Authorize(AuthenticationSchemes = ApiKeyAuthenticationHandler.SchemeName)]
    public async Task<IActionResult> WhoAmI(CancellationToken ct)
        => KeyCaller() is var (memberId, keyId) ? Translate(await service.WhoAmIAsync(memberId, keyId, ct)) : Unauthorized();

    /// <summary>The calling key revokes itself.</summary>
    [HttpDelete("session")]
    [Authorize(AuthenticationSchemes = ApiKeyAuthenticationHandler.SchemeName)]
    public async Task<IActionResult> EndSession(CancellationToken ct)
        => KeyCaller() is var (memberId, keyId) ? Translate(await service.EndSessionAsync(memberId, keyId, ct)) : Unauthorized();

    private Guid? MemberId()
        => Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value, out var id) && id != Guid.Empty ? id : null;

    private (Guid MemberId, Guid KeyId)? KeyCaller()
        => MemberId() is { } memberId && Guid.TryParse(User.FindFirst("ApiKeyId")?.Value, out var keyId) ? (memberId, keyId) : null;

    private IActionResult Translate<T>(AZOAResult<T> result)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        return result.IsError ? StatusCode(StatusFor(result.Code), result) : Ok(result);
    }

    private static int StatusFor(string? code) => code switch
    {
        DevKitCodes.InvalidRequest or DevKitCodes.InvalidGrant or DevKitCodes.AuthorizationPending => StatusCodes.Status400BadRequest,
        DevKitCodes.CodeNotFound or AzoaErrorCodes.NotFound => StatusCodes.Status404NotFound,
        DevKitCodes.TooManyAttempts or DevKitCodes.SlowDown => StatusCodes.Status429TooManyRequests,
        DevKitCodes.ExpiredToken => StatusCodes.Status410Gone,
        DevKitCodes.AccessDenied or DevKitCodes.Unavailable or DeveloperAccessCodes.Required => StatusCodes.Status403Forbidden,
        _ => StatusCodes.Status503ServiceUnavailable,
    };

    /// <summary>Coarse requester hint for the approval screen: masked address plus a short client string.</summary>
    private static string RequesterHint(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        var place = address switch
        {
            null => "unknown address",
            { AddressFamily: AddressFamily.InterNetwork } v4 => string.Join('.', v4.GetAddressBytes().Take(3)) + ".x",
            { } other when other.IsIPv4MappedToIPv6 => string.Join('.', other.MapToIPv4().GetAddressBytes().Take(3)) + ".x",
            { } v6 => string.Join(':', v6.GetAddressBytes().Chunk(2).Take(3).Select(pair => Convert.ToHexString(pair).ToLowerInvariant())) + "::",
        };
        var agent = new string(context.Request.Headers.UserAgent.ToString().Where(character => character is >= ' ' and <= '~').Take(40).ToArray()).Trim();
        return agent.Length == 0 ? place : $"{place} / {agent}";
    }
}
