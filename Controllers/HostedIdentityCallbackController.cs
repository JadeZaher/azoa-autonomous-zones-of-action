using System.Text;
using AZOA.WebAPI.Services.HostedSessions;
using AZOA.WebAPI.Models.HostedSessions;
using AZOA.WebAPI.Providers.Kyc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>Authenticates versioned identity callbacks before authoritative recovery.</summary>
[ApiController]
[Route("api/kyc/callback")]
[AllowAnonymous]
[EnableRateLimiting(KycCallbackController.RateLimitPolicy)]
public sealed class HostedIdentityCallbackController(HostedIdentityRecovery recovery) : ControllerBase
{
    /// <summary>Exact route segment to adapter key; anything else is refused, never re-routed.</summary>
    private static readonly IReadOnlyDictionary<string, string> RouteAdapters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["veriff"] = "veriff",
        ["generic-hosted"] = "generic-hosted",
    };

    [HttpPost("veriff")]
    [HttpPost("generic-hosted")]
    [RequestSizeLimit(65536)]
    [Consumes("application/json")]
    public async Task<IActionResult> Callback(CancellationToken ct)
    {
        var segment = Request.Path.Value?.TrimEnd('/').Split('/').LastOrDefault();
        return segment is not null && RouteAdapters.TryGetValue(segment, out var adapter)
            ? await ReceiveAsync(adapter, 65536, ct)
            : Accepted();
    }

    /// <summary>Didit webhooks embed the decision, so the body bound is larger; the body is still only a trigger.</summary>
    [HttpPost("didit")]
    [RequestSizeLimit(DiditKycProviderService.MaxPayloadBytes)]
    [Consumes("application/json")]
    public Task<IActionResult> Didit(CancellationToken ct)
        => ReceiveAsync(DiditKycProviderService.ProviderKeyValue, DiditKycProviderService.MaxPayloadBytes, ct);

    // The raw bytes are decoded strictly and never re-serialised: signatures cover the exact body.
    private async Task<IActionResult> ReceiveAsync(string adapter, int limit, CancellationToken ct)
    {
        if (Request.ContentLength > limit) return Accepted();
        var bytes = new byte[limit + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await Request.Body.ReadAsync(bytes.AsMemory(length), ct);
            if (read == 0) break;
            length += read;
        }
        if (length > limit) return Accepted();
        string body;
        try { body = new UTF8Encoding(false, true).GetString(bytes, 0, length); }
        catch (DecoderFallbackException) { return Accepted(); }
        var headers = Request.Headers.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var result = await recovery.CallbackAsync(adapter, body, headers, ct);
        return result == HostedIdentityCallbackDisposition.Retry ? StatusCode(503) : Accepted();
    }
}
