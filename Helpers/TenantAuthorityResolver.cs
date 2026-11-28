using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Helpers;

/// <summary>The one place that understands both the owner-key and the act_as_tenant child-credential paths; see Helpers/AGENTS.md §tenant-authority-resolver.</summary>
public sealed class TenantAuthorityResolver : ITenantAuthorityResolver
{
    /// <inheritdoc/>
    public Task<TenantAuthorityDecision> ResolveAsync(ClaimsPrincipal principal, Guid subjectTenantId, string requiredScope,
        CancellationToken ct = default)
        => Task.FromResult(Resolve(principal, subjectTenantId, requiredScope));

    /// <summary>Full decision: no scope is Denied; no acting tenant is Owner; an acting tenant equal to the subject is ChildCredential; any other acting tenant is Denied.</summary>
    public static TenantAuthorityDecision Resolve(ClaimsPrincipal principal, Guid subjectTenantId, string requiredScope)
    {
        if (!principal.HasScope(requiredScope)) return new TenantAuthorityDecision.Denied(requiredScope);
        return principal.GetActingTenantId() switch
        {
            null => new TenantAuthorityDecision.Owner(subjectTenantId),
            { } acting when acting == subjectTenantId => new TenantAuthorityDecision.ChildCredential(acting),
            _ => new TenantAuthorityDecision.Denied(requiredScope),
        };
    }

    /// <summary>Owner-key core kept for existing endpoints: scope alone decides, and an acting-tenant mismatch stays the caller's own refusal.</summary>
    public static TenantAuthorityDecision ResolveOwnerKey(ClaimsPrincipal principal, Guid subjectTenantId, string requiredScope)
        => principal.HasScope(requiredScope)
            ? new TenantAuthorityDecision.Owner(subjectTenantId)
            : new TenantAuthorityDecision.Denied(requiredScope);

    /// <summary>Owner-key check for the provisioning scope that defines a tenant caller.</summary>
    public static TenantAuthorityDecision ResolveTenant(ClaimsPrincipal principal, Guid subjectTenantId)
        => ResolveOwnerKey(principal, subjectTenantId, AzoaScopes.TenantProvision);

    /// <summary>Policy-lambda form of <see cref="ResolveTenant"/>.</summary>
    public static bool IsTenant(ClaimsPrincipal principal)
        => ResolveTenant(principal, Guid.Empty).IsGranted;

    /// <summary>Stored-state authority: the subject is an active user with a live provisioning key (delegates to <see cref="TenantAuthority"/>).</summary>
    public static Task<AZOAResult<bool>> CheckStoredOwnerAsync(Guid tenantId, IUserStore users, IApiKeyStore apiKeys,
        DateTimeOffset now, CancellationToken ct = default)
        => TenantAuthority.CheckAsync(tenantId, users, apiKeys, now, ct);
}
