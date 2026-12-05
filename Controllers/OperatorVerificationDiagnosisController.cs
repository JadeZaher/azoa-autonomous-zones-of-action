using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// Operator-only: why the KYC gate allows or refuses a user (deciding factor and AML hold cause); see
/// <c>Services/Kyc/AGENTS.md</c> §gate-diagnosis. Node admins need <c>kyc.read</c>; the read is chained as a <c>read</c> audit row.
/// </summary>
[ApiController]
[Route("api/operator")]
[Authorize(Policy = "NodeOperatorSession")]
public sealed class OperatorVerificationDiagnosisController(IKycGateDiagnostics diagnostics) : ControllerBase
{
    /// <summary>The gate verdict for <paramref name="userId"/> in the node scope, or in <paramref name="tenantId"/>'s lineage.</summary>
    [HttpGet("users/{userId:guid}/verification-diagnosis")]
    public async Task<ActionResult<AZOAResult<KycGateDiagnosis>>> Diagnose(Guid userId, [FromQuery] Guid? tenantId, CancellationToken ct)
        => Ok(AZOAResult<KycGateDiagnosis>.Success(await diagnostics.DiagnoseAsync(userId, tenantId is { } id && id != Guid.Empty ? id : null, ct)));
}
