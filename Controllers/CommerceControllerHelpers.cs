// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.NodeAdmin;
using Microsoft.AspNetCore.Mvc;

namespace AZOA.WebAPI.Controllers;

/// <summary>Shared sub-product authorization and result translation for partner commerce controllers.</summary>
internal static class CommerceControllerHelpers
{
    public static async Task<ActionResult<AZOAResult<T>>?> AuthorizeSubProductAsync<T>(
        ControllerBase controller,
        ICommerceMoneyStore store,
        string subProductId,
        bool isMutation,
        CancellationToken ct)
    {
        // I14: unknown, offboarded, and foreign sub-products all return indistinguishable 404 NotFound.
        var subProduct = await store.GetSubProductAsync(subProductId, ct);
        if (subProduct is null || string.Equals(subProduct.State, "offboarded", StringComparison.Ordinal))
            return controller.NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));

        var user = controller.User;
        var isAuthorizedOperator = controller.HttpContext.TryGetOperatorActor(out _)
            && (!isMutation || NodeAdminClaims.IsNodeAdmin(user) || user.HasScope(AzoaScopes.Operator));
        if (!isAuthorizedOperator)
        {
            if (string.IsNullOrWhiteSpace(subProduct.IdentityTenantId)
                || !Guid.TryParse(subProduct.IdentityTenantId, out var ownerTenantId))
            {
                return controller.NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
            }

            var isApiKey = string.Equals(user.FindFirst("AuthMethod")?.Value, "ApiKey", StringComparison.OrdinalIgnoreCase);
            if (isApiKey)
            {
                var decision = TenantAuthorityResolver.Resolve(user, ownerTenantId, ProvisioningScopeGate.Scope);
                if (decision is TenantAuthorityDecision.Denied)
                    return controller.NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
            }
            else
            {
                var decision = TenantAuthorityResolver.Resolve(user, ownerTenantId, ProvisioningScopeGate.Scope);
                if (decision is TenantAuthorityDecision.Denied)
                {
                    var callerId = user.FindFirst("UserId")?.Value
                        ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                        ?? user.FindFirst("sub")?.Value;
                    var ownsTenant = user.IsFirstPartyLogin()
                        && string.Equals(callerId, subProduct.IdentityTenantId, StringComparison.OrdinalIgnoreCase);
                    if (!ownsTenant)
                        return controller.NotFound(AZOAResult<T>.FailureWithCode("Sub-product not found.", AzoaErrorCodes.NotFound));
                }
            }
        }

        if (isMutation
            && (string.Equals(subProduct.State, "frozen", StringComparison.Ordinal)
                || string.Equals(subProduct.Circuit, "open", StringComparison.Ordinal)))
        {
            return controller.StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                AZOAResult<T>.FailureWithCode(
                    "Sub-product is frozen or circuit-open; money mutations are refused.",
                    AzoaErrorCodes.DependencyUnavailable));
        }

        return null;
    }

    public static ActionResult<AZOAResult<T>> Translate<T>(ControllerBase controller, AZOAResult<T> result)
    {
        if (!result.IsError)
            return controller.Ok(result);
        return result.Code switch
        {
            AzoaErrorCodes.Forbidden => controller.StatusCode(StatusCodes.Status403Forbidden, result),
            AzoaErrorCodes.NotFound => controller.NotFound(result),
            AzoaErrorCodes.Conflict => controller.Conflict(result),
            AzoaErrorCodes.InvalidRequest
                or AzoaErrorCodes.PolicyUnavailable
                or AzoaErrorCodes.OperationNotAllowed => controller.BadRequest(result),
            AzoaErrorCodes.DependencyUnavailable => controller.StatusCode(StatusCodes.Status503ServiceUnavailable, result),
            _ => controller.StatusCode(StatusCodes.Status503ServiceUnavailable, result),
        };
    }
}
