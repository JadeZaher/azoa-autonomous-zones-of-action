// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Subscriptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

[ApiController]
[Route("api/commerce/sub-products/{subProductId}")]
[Authorize]
public sealed class CommerceSubscriptionsController(
    ICommerceMoneyStore store,
    CommerceSubscriptionService subscriptions) : ControllerBase
{
    [HttpPost("subscriptions/checkout")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<CreateCommerceSubscriptionCheckoutResponse>>> CreateCheckout(
        string subProductId,
        [FromBody] CreateCommerceSubscriptionCheckoutRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<CreateCommerceSubscriptionCheckoutResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await subscriptions.CreateCheckoutAsync(subProductId, request, ct));
    }

    [HttpPost("subscriptions/{subscriptionId}/cancel")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<CancelCommerceSubscriptionResponse>>> Cancel(
        string subProductId,
        string subscriptionId,
        [FromBody] CancelCommerceSubscriptionRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<CancelCommerceSubscriptionResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await subscriptions.CancelAsync(subProductId, subscriptionId, request, ct));
    }

    [HttpPost("subscriptions/{subscriptionId}/change-price")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<ChangeCommerceSubscriptionPriceResponse>>> ChangePrice(
        string subProductId,
        string subscriptionId,
        [FromBody] ChangeCommerceSubscriptionPriceRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<ChangeCommerceSubscriptionPriceResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await subscriptions.ChangePriceAsync(subProductId, subscriptionId, request, ct));
    }

    [HttpPost("portal-sessions")]
    [EnableRateLimiting("financial")]
    [RequestSizeLimit(32768)]
    public async Task<ActionResult<AZOAResult<CreateCommercePortalSessionResponse>>> CreatePortalSession(
        string subProductId,
        [FromBody] CreateCommercePortalSessionRequest request,
        CancellationToken ct)
    {
        if (await CommerceControllerHelpers.AuthorizeSubProductAsync<CreateCommercePortalSessionResponse>(
                this, store, subProductId, isMutation: true, ct) is { } denied)
        {
            return denied;
        }

        return CommerceControllerHelpers.Translate(this, await subscriptions.CreatePortalSessionAsync(subProductId, request, ct));
    }
}
