// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Holds;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

[ApiController]
[Route("api/commerce/sub-products/{subProductId}")]
[Authorize]
public sealed class CommerceHoldsController(
    ICommerceMoneyStore store,
    CommerceHoldService holds) : ControllerBase
{
    [HttpPost("holds")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<CreateCommerceHoldResponse>>> CreateHold(
        string subProductId,
        [FromBody] CreateCommerceHoldRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<CreateCommerceHoldResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await holds.CreateHoldAsync(subProductId, request, ct));
    }

    [HttpPost("holds/{holdId}/capture")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<CaptureCommerceHoldResponse>>> CaptureHold(
        string subProductId,
        string holdId,
        [FromBody] CaptureCommerceHoldRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<CaptureCommerceHoldResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await holds.CaptureHoldAsync(subProductId, holdId, request, ct));
    }

    [HttpGet("holds/{holdId}")]
    public async Task<ActionResult<AZOAResult<GetCommerceHoldResponse>>> GetHold(
        string subProductId,
        string holdId,
        [FromQuery] string environment = "test",
        CancellationToken ct = default)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<GetCommerceHoldResponse>(
                this, store, subProductId, isMutation: false, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await holds.GetHoldAsync(subProductId, holdId, environment, ct));
    }

    [HttpPost("holds/{holdId}/release")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<ReleaseCommerceHoldResponse>>> ReleaseHold(
        string subProductId,
        string holdId,
        [FromBody] ReleaseCommerceHoldRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<ReleaseCommerceHoldResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await holds.ReleaseHoldAsync(subProductId, holdId, request, ct));
    }

    [HttpPost("holds/{holdId}/refund")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<RefundCommerceHoldResponse>>> RefundHold(
        string subProductId,
        string holdId,
        [FromBody] RefundCommerceHoldRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<RefundCommerceHoldResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await holds.RefundHoldAsync(subProductId, holdId, request, ct));
    }

    [HttpPost("holds/{holdId}/payout")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<PayoutCommerceHoldResponse>>> PayoutHold(
        string subProductId,
        string holdId,
        [FromBody] PayoutCommerceHoldRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<PayoutCommerceHoldResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await holds.PayoutHoldAsync(subProductId, holdId, request, ct));
    }
}
