using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Models.OperatorAttestation;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.NodeAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// Testing-only operator attestation of a user's KYC or a tenant's KYB; see <c>Services/OperatorAttestation/AGENTS.md</c>.
/// Operator sessions only (never API keys or tenant principals); writes need a recent login.
/// </summary>
[ApiController]
[Route("api/operator")]
[Authorize(Policy = "NodeOperatorSession")]
public sealed class OperatorVerificationAttestationController(IOperatorAttestationService service) : ControllerBase
{
    [HttpPost("users/{userId:guid}/kyc-attestation")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(4096)]
    public Task<IActionResult> AttestUser(Guid userId, [FromBody] AttestVerificationRequest request, CancellationToken ct)
        => Attest(AttestationKinds.Kyc, userId, request, ct);

    [HttpDelete("users/{userId:guid}/kyc-attestation")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(4096)]
    public Task<IActionResult> WithdrawUser(Guid userId, [FromBody] WithdrawVerificationAttestationRequest request, CancellationToken ct)
        => Withdraw(AttestationKinds.Kyc, userId, request, ct);

    [HttpGet("users/{userId:guid}/kyc-attestation")]
    public async Task<IActionResult> GetUser(Guid userId, CancellationToken ct)
        => Translate(await service.GetAsync(AttestationKinds.Kyc, userId, ct));

    [HttpPost("tenants/{tenantId:guid}/kyb-attestation")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(4096)]
    public Task<IActionResult> AttestTenant(Guid tenantId, [FromBody] AttestVerificationRequest request, CancellationToken ct)
        => Attest(AttestationKinds.Kyb, tenantId, request, ct);

    [HttpDelete("tenants/{tenantId:guid}/kyb-attestation")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(4096)]
    public Task<IActionResult> WithdrawTenant(Guid tenantId, [FromBody] WithdrawVerificationAttestationRequest request, CancellationToken ct)
        => Withdraw(AttestationKinds.Kyb, tenantId, request, ct);

    [HttpGet("tenants/{tenantId:guid}/kyb-attestation")]
    public async Task<IActionResult> GetTenant(Guid tenantId, CancellationToken ct)
        => Translate(await service.GetAsync(AttestationKinds.Kyb, tenantId, ct));

    [HttpGet("verification-attestations")]
    public async Task<IActionResult> List([FromQuery] string? kind, CancellationToken ct)
        => kind is not null && !AttestationKinds.IsKnown(kind)
            ? BadRequest(AZOAResult<object>.FailureWithCode("kind must be kyc or kyb.", AzoaErrorCodes.InvalidRequest))
            : Translate(await service.ListAsync(kind, ct));

    [HttpGet("verification-attestations/audit")]
    public async Task<IActionResult> Audit([FromQuery] string? kind, [FromQuery] Guid? subjectId, [FromQuery] int limit = 50, CancellationToken ct = default)
        => kind is not null && !AttestationKinds.IsKnown(kind)
            ? BadRequest(AZOAResult<object>.FailureWithCode("kind must be kyc or kyb.", AzoaErrorCodes.InvalidRequest))
            : Translate(await service.ListAuditAsync(kind, subjectId, limit, ct));

    private async Task<IActionResult> Attest(string kind, Guid subjectId, AttestVerificationRequest request, CancellationToken ct)
    {
        if (!HttpContext.TryGetOperatorActor(out var actor)) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        return Translate(await service.AttestAsync(kind, subjectId, request ?? new AttestVerificationRequest(), actor, ct));
    }

    private async Task<IActionResult> Withdraw(string kind, Guid subjectId, WithdrawVerificationAttestationRequest request, CancellationToken ct)
    {
        if (!HttpContext.TryGetOperatorActor(out var actor)) return Unauthorized();
        Response.Headers.CacheControl = "no-store";
        return Translate(await service.WithdrawAsync(kind, subjectId, request ?? new WithdrawVerificationAttestationRequest(), actor, ct));
    }

    private IActionResult Translate<T>(AZOAResult<T> result)
        => !result.IsError ? Ok(result) : StatusCode(result.Code switch
        {
            AzoaErrorCodes.NotFound => StatusCodes.Status404NotFound,
            AzoaErrorCodes.Conflict => StatusCodes.Status409Conflict,
            AzoaErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
            AzoaErrorCodes.InvalidRequest => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status503ServiceUnavailable,
        }, result);
}
