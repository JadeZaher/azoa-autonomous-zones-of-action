// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Orders;
using AZOA.WebAPI.Services.Commerce.Payouts;
using AZOA.WebAPI.Services.Commerce.Refunds;
using AZOA.WebAPI.Services.NodeAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

[ApiController]
[Route("api/commerce/sub-products/{subProductId}")]
[Authorize]
public sealed class CommerceController(
    ICommerceMoneyStore store,
    CommerceOrderService orders,
    CommerceReleaseService releases,
    CommercePayoutService payouts,
    CommerceRefundService refunds,
    ICommercePayoutApprovalGate? payoutApprovalGate = null) : ControllerBase
{
    [HttpPost("orders")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<CreateCommerceOrderResponse>>> CreateOrder(
        string subProductId,
        [FromBody] CreateCommerceOrderRequest request,
        CancellationToken ct)
    {
        if (await AuthorizeSubProductAsync<CreateCommerceOrderResponse>(subProductId, isMutation: true, ct) is { } denied)
            return denied;
        return Translate(await orders.CreateOrderAsync(subProductId, request, ct));
    }

    [HttpGet("orders/{orderId}")]
    public async Task<ActionResult<AZOAResult<CommerceOrderDetailResponse>>> GetOrder(
        string subProductId,
        string orderId,
        CancellationToken ct)
    {
        if (await AuthorizeSubProductAsync<CommerceOrderDetailResponse>(subProductId, isMutation: false, ct) is { } denied)
            return denied;
        return Translate(await orders.GetOrderAsync(subProductId, orderId, ct));
    }

    [HttpPost("orders/{orderId}/release")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<CommerceReleaseResponse>>> ReleaseOrder(
        string subProductId,
        string orderId,
        CancellationToken ct)
    {
        if (await AuthorizeSubProductAsync<CommerceReleaseResponse>(subProductId, isMutation: true, ct) is { } denied)
            return denied;
        return Translate(await releases.ReleaseOrderEarningsAsync(subProductId, orderId, ct));
    }

    [HttpPost("payouts/run")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<RunCommercePayoutResponse>>> RunPayouts(
        string subProductId,
        [FromBody] RunCommercePayoutRequest request,
        CancellationToken ct)
    {
        if (await AuthorizeSubProductAsync<RunCommercePayoutResponse>(subProductId, isMutation: true, ct) is { } denied)
            return denied;
        if (payoutApprovalGate is not null
            && !payoutApprovalGate.Validate(
                subProductId,
                request.Environment ?? string.Empty,
                Request?.Headers[HmacPayoutApprovalGate.ApprovalHeader].ToString(),
                Request?.Headers[HmacPayoutApprovalGate.TimestampHeader].ToString(),
                out var failureReason))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                    failureReason ?? "Payout step-up approval required.",
                    AzoaErrorCodes.Forbidden));
        }
        return Translate(await payouts.RunPayoutsAsync(subProductId, request, ct));
    }

    [HttpPost("orders/{orderId}/refunds")]
    [EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<CommerceRefundOutcomeResponse>>> RefundOrder(
        string subProductId,
        string orderId,
        [FromBody] CreateCommerceRefundRequest request,
        CancellationToken ct)
    {
        if (await AuthorizeSubProductAsync<CommerceRefundOutcomeResponse>(subProductId, isMutation: true, ct) is { } denied)
            return denied;
        var result = await refunds.RefundOrderAsync(subProductId, orderId, request, ct);
        if (!result.IsError && result.Result?.AwaitsCredentials == true)
            return StatusCode(StatusCodes.Status202Accepted, result);
        return Translate(result);
    }

    private async Task<ActionResult<AZOAResult<T>>?> AuthorizeSubProductAsync<T>(
        string subProductId, bool isMutation, CancellationToken ct)
    {
        // I14: unknown, offboarded, and foreign sub-products all return indistinguishable 404 NotFound.
        var subProduct = await store.GetSubProductAsync(subProductId, ct);
        if (subProduct is null || string.Equals(subProduct.State, "offboarded", StringComparison.Ordinal))
            return NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));

        var isAuthorizedOperator = HttpContext.TryGetOperatorActor(out _)
            && (!isMutation || NodeAdminClaims.IsNodeAdmin(User) || User.HasScope(AzoaScopes.Operator));
        if (!isAuthorizedOperator)
        {
            if (string.IsNullOrWhiteSpace(subProduct.IdentityTenantId)
                || !Guid.TryParse(subProduct.IdentityTenantId, out var ownerTenantId))
            {
                return NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
            }

            var isApiKey = string.Equals(User.FindFirst("AuthMethod")?.Value, "ApiKey", StringComparison.OrdinalIgnoreCase);
            if (isApiKey)
            {
                var decision = TenantAuthorityResolver.Resolve(User, ownerTenantId, ProvisioningScopeGate.Scope);
                if (decision is TenantAuthorityDecision.Denied)
                    return NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
            }
            else
            {
                // First-party session caller: child credentials without tenant:provision are rejected.
                var decision = TenantAuthorityResolver.Resolve(User, ownerTenantId, ProvisioningScopeGate.Scope);
                if (decision is TenantAuthorityDecision.Denied)
                {
                    var callerId = User.FindFirst("UserId")?.Value
                        ?? User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                        ?? User.FindFirst("sub")?.Value;
                    var ownsTenant = User.IsFirstPartyLogin()
                        && string.Equals(callerId, subProduct.IdentityTenantId, StringComparison.OrdinalIgnoreCase);
                    if (!ownsTenant)
                        return NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
                }
            }
        }

        if (isMutation
            && (string.Equals(subProduct.State, "frozen", StringComparison.Ordinal)
                || string.Equals(subProduct.Circuit, "open", StringComparison.Ordinal)))
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                AZOAResult<T>.FailureWithCode(
                    "Sub-product is frozen or circuit-open; money mutations are refused.",
                    AzoaErrorCodes.DependencyUnavailable));
        }

        return null;
    }

    private ActionResult<AZOAResult<T>> Translate<T>(AZOAResult<T> result)
    {
        if (!result.IsError)
            return Ok(result);
        return result.Code switch
        {
            CommerceOrderService.CounselApprovalRequiredCode
                or AzoaErrorCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, result),
            AzoaErrorCodes.NotFound => NotFound(result),
            AzoaErrorCodes.Conflict
                or CommerceReleaseService.OpenRefundBlocksReleaseCode
                or CommerceReleaseService.OrderRefundedOrCanceledCode
                or CommerceRefundService.PayoutInFlightCode
                or CommercePayoutService.InsufficientBalanceCode => Conflict(result),
            AzoaErrorCodes.InvalidRequest
                or AzoaErrorCodes.PolicyUnavailable
                or AzoaErrorCodes.OperationNotAllowed => BadRequest(result),
            CommercePayoutService.UnitLiabilityCeilingUnsetCode
                or AzoaErrorCodes.DependencyUnavailable => StatusCode(StatusCodes.Status503ServiceUnavailable, result),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, result),
        };
    }
}
