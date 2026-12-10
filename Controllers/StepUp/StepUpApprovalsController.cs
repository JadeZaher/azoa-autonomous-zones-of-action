using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.StepUp;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.StepUp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers.StepUp;

/// <summary>Maps typed step-up results to the home-node status codes (404 unknown, 409 decided, 410 expired, 422 verification).</summary>
internal static class StepUpHttp
{
    private static readonly HashSet<string> Unprocessable = new(StringComparer.Ordinal)
    {
        "CONTEXT_MISMATCH", "AUDIENCE_MISMATCH", "DIGEST_MISMATCH", "KEYSET_MISMATCH", "POLICY_UNMET",
        "UNSUPPORTED_ALGORITHM", "UNEXPECTED_SIGNATURE", "MISSING_SIGNATURE", "BAD_SIGNATURE", StepUpErrorCodes.DuplicateAlgorithm,
    };

    public static int StatusFor(string? code) => code switch
    {
        StepUpErrorCodes.NotFound or StepUpErrorCodes.NoEnrolledDevice => StatusCodes.Status404NotFound,
        StepUpErrorCodes.AlreadyDecided or AzoaErrorCodes.Conflict => StatusCodes.Status409Conflict,
        StepUpErrorCodes.Expired => StatusCodes.Status410Gone,
        StepUpErrorCodes.Unauthorized => StatusCodes.Status401Unauthorized,
        StepUpErrorCodes.FreshLoginRequired => StatusCodes.Status403Forbidden,
        not null when Unprocessable.Contains(code) => StatusCodes.Status422UnprocessableEntity,
        _ => StatusCodes.Status400BadRequest,
    };

    /// <summary>No-store, allowlist body: the DTO on success, <c>{ code, message }</c> on failure.</summary>
    public static IActionResult Render<T>(ControllerBase controller, AZOAResult<T> result, int successStatus = StatusCodes.Status200OK)
    {
        controller.Response.Headers.CacheControl = "no-store";
        return result.IsError || result.Result is null
            ? controller.StatusCode(StatusFor(result.Code), new { code = result.Code ?? StepUpErrorCodes.InvalidRequest, message = result.Message })
            : controller.StatusCode(successStatus, result.Result);
    }
}

/// <summary>
/// Relying-party approval API (tenant API key with <c>stepup:request</c>) and the device-facing approval routes
/// (device token). See Services/StepUp/AGENTS.md.
/// </summary>
[ApiController, Route("api/stepup")]
public sealed class StepUpApprovalsController(IStepUpApprovalService approvals) : ControllerBase
{
    /// <summary>Creates an approval for a pairwise subject. Idempotent on the required <c>Idempotency-Key</c>.</summary>
    [HttpPost("approvals"), Authorize, EnableRateLimiting("financial")]
    public async Task<IActionResult> Create([FromBody] CreateApprovalRequest request, CancellationToken ct)
    {
        if (TenantOfRequestingKey() is not { } tenant) return StatusCode(StatusCodes.Status403Forbidden);
        var key = Request.Headers["Idempotency-Key"].ToString();
        return StepUpHttp.Render(this, await approvals.CreateForClientAsync(tenant, request, key, ct), StatusCodes.Status201Created);
    }

    /// <summary>Polls one approval; a foreign tenant's id is indistinguishable from a missing one.</summary>
    [HttpGet("approvals/{requestId}"), Authorize]
    public async Task<IActionResult> Get(string requestId, CancellationToken ct)
        => TenantOfRequestingKey() is { } tenant
            ? StepUpHttp.Render(this, await approvals.GetForClientAsync(tenant, requestId, ct))
            : StatusCode(StatusCodes.Status403Forbidden);

    /// <summary>The device's pending requests, exactly as stored and signed.</summary>
    [HttpGet("devices/{deviceId}/approvals"), AllowAnonymous, CredentialFreePublicEndpoint, EnableRateLimiting("financial")]
    public async Task<IActionResult> ListForDevice(string deviceId, CancellationToken ct)
    {
        var result = await approvals.ListForDeviceAsync(deviceId, DeviceToken(), ct);
        if (result.IsError) return StepUpHttp.Render(this, result);
        IReadOnlyList<System.Text.Json.JsonElement> requests = result.Result!.Select(item => item.Request).ToList();
        return StepUpHttp.Render(this, AZOAResult<IReadOnlyList<System.Text.Json.JsonElement>>.Success(requests));
    }

    /// <summary>Device decision: hybrid signatures over the stored request.</summary>
    [HttpPost("approvals/{requestId}/decision"), AllowAnonymous, CredentialFreePublicEndpoint, EnableRateLimiting("financial")]
    public async Task<IActionResult> Decide(string requestId, [FromBody] DeviceDecisionRequest request, CancellationToken ct)
        => DeviceId() is { } deviceId
            ? StepUpHttp.Render(this, await approvals.DecideAsync(deviceId, DeviceToken(), requestId, request.Signatures, ct))
            : StepUpHttp.Render(this, AZOAResult<ApprovalStatusResponse>.FailureWithCode("Device not authenticated.", StepUpErrorCodes.Unauthorized));

    /// <summary>Device refusal; needs no signature.</summary>
    [HttpPost("approvals/{requestId}/reject"), AllowAnonymous, CredentialFreePublicEndpoint, EnableRateLimiting("financial")]
    public async Task<IActionResult> Reject(string requestId, CancellationToken ct)
        => DeviceId() is { } deviceId
            ? StepUpHttp.Render(this, await approvals.RejectAsync(deviceId, DeviceToken(), requestId, ct))
            : StepUpHttp.Render(this, AZOAResult<ApprovalStatusResponse>.FailureWithCode("Device not authenticated.", StepUpErrorCodes.Unauthorized));

    private string? DeviceToken() => Request.Headers[StepUpErrorCodes.DeviceTokenHeader].FirstOrDefault();

    private string? DeviceId() => StepUpDeviceRules.TryReadDeviceId(DeviceToken(), out var id) ? id : null;

    // Only a tenant's own API key that explicitly carries stepup:request; never a login JWT or a delegated child token.
    private Guid? TenantOfRequestingKey()
        => User.IsApiKey() && User.GetActingTenantOrPrincipalTenantId() is { } tenant
           && TenantAuthorityResolver.Resolve(User, tenant, AzoaScopes.StepUpRequest) is TenantAuthorityDecision.Owner
            ? tenant
            : null;
}
