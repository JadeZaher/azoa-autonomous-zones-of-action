// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Registration;
using AZOA.WebAPI.Services.NodeAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

[ApiController]
[Route("api/operator/commerce")]
[Authorize(Policy = "NodeOperatorSession")]
public sealed class CommerceOperatorController(
    CommerceSubProductService subProducts,
    CommerceProjectTrackingService projectTracking,
    CommerceHolonBackfillService? holonBackfill = null) : ControllerBase
{
    [HttpPost("sub-products")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(16384)]
    public async Task<ActionResult<AZOAResult<RegisterBrokerSubProductResponse>>> RegisterSubProduct(
        [FromBody] RegisterBrokerSubProductRequest request,
        CancellationToken ct)
    {
        if (!HttpContext.TryGetOperatorActor(out var operatorActor))
            return Unauthorized();
        return Translate(await subProducts.RegisterBrokerSubProductAsync(request, operatorActor.AuditActor, ct));
    }

    [HttpGet("projects")]
    public async Task<ActionResult<AZOAResult<IReadOnlyList<CommerceProjectSummary>>>> ListProjects(CancellationToken ct)
        => Translate(await projectTracking.ListProjectsAsync(ct));

    [HttpGet("stripe/readiness")]
    public async Task<ActionResult<AZOAResult<CommerceConnectReadinessResponse>>> CheckReadiness(
        [FromQuery] string environment = "test",
        CancellationToken ct = default)
        => Translate(await projectTracking.CheckConnectReadinessAsync(environment, ct));

    [HttpPost("holons/backfill")]
    [Authorize(Policy = "RecentNodeOperatorSession")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<CommerceHolonBackfillResult>>> BackfillHolons(
        [FromQuery] string? environment = null,
        CancellationToken ct = default)
    {
        if (!HttpContext.TryGetOperatorActor(out _))
            return Unauthorized();
        if (holonBackfill is null)
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                AZOAResult<CommerceHolonBackfillResult>.FailureWithCode(
                    "Commerce holon backfill service is unavailable.",
                    AzoaErrorCodes.DependencyUnavailable));

        if (!string.IsNullOrWhiteSpace(environment))
        {
            var env = environment.Trim().ToLowerInvariant();
            if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
                return BadRequest(AZOAResult<CommerceHolonBackfillResult>.FailureWithCode(
                    "Environment must be 'test' or 'live'.",
                    AzoaErrorCodes.InvalidRequest));
        }

        return Ok(AZOAResult<CommerceHolonBackfillResult>.Success(await holonBackfill.BackfillAsync(environment, ct)));
    }

    private ActionResult<AZOAResult<T>> Translate<T>(AZOAResult<T> result)
    {
        if (!result.IsError)
            return Ok(result);
        return result.Code switch
        {
            AzoaErrorCodes.NotFound => NotFound(result),
            AzoaErrorCodes.Conflict => Conflict(result),
            AzoaErrorCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, result),
            AzoaErrorCodes.InvalidRequest
                or AzoaErrorCodes.PolicyUnavailable
                or AzoaErrorCodes.OperationNotAllowed => BadRequest(result),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, result),
        };
    }
}
