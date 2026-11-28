using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Responses;
using Microsoft.AspNetCore.Authorization;

namespace AZOA.WebAPI.Helpers;

/// <summary>The only tenant-checking authority entry point (owner-key and act_as_tenant child-credential paths); see Helpers/AGENTS.md §tenant-authority-resolver.</summary>
public sealed class TenantAuthorityResolver(ITenantRoleDirectory roles) : ITenantAuthorityResolver
{
    /// <inheritdoc/>
    public Task<TenantAuthorityDecision> ResolveAsync(ClaimsPrincipal principal, Guid subjectTenantId, string requiredScope,
        CancellationToken ct = default)
        => Task.FromResult(Resolve(principal, subjectTenantId, requiredScope));

    /// <inheritdoc/>
    public async Task<TenantAuthorityDecision> ResolveRoleAsync(ClaimsPrincipal principal, Guid subjectTenantId, string requiredRole,
        CancellationToken ct = default)
    {
        var caller = principal.IsFirstPartyLogin() ? PrincipalOwnTenantId(principal) : null;
        if (caller is not { } userId || subjectTenantId == Guid.Empty || !TenantRoles.IsKnown(requiredRole))
            return new TenantAuthorityDecision.Denied(RoleDemand(requiredRole));
        return ResolveRole(subjectTenantId, requiredRole, await roles.GetActiveRolesAsync(subjectTenantId, userId, ct));
    }

    /// <summary>Pure role decision over the stored roles of an active membership (null = no active membership); roles never imply each other, and <c>member</c> needs only the membership.</summary>
    public static TenantAuthorityDecision ResolveRole(Guid subjectTenantId, string requiredRole, IReadOnlyList<string>? activeRoles)
        => activeRoles is not null && (requiredRole == TenantRoles.Member || activeRoles.Contains(requiredRole, StringComparer.Ordinal))
            ? new TenantAuthorityDecision.TenantRole(subjectTenantId, requiredRole)
            : new TenantAuthorityDecision.Denied(RoleDemand(requiredRole));

    private static string RoleDemand(string role) => "role:" + role;

    /// <summary>Full decision: no scope is Denied; an acting tenant must equal the subject (ChildCredential); without one a non-child principal's own tenant must equal the subject (Owner); a child credential never resolves to Owner.</summary>
    public static TenantAuthorityDecision Resolve(ClaimsPrincipal principal, Guid subjectTenantId, string requiredScope)
    {
        if (subjectTenantId == Guid.Empty || !principal.HasScope(requiredScope))
            return new TenantAuthorityDecision.Denied(requiredScope);
        return principal.GetActingTenantId() switch
        {
            { } acting when acting == subjectTenantId => new TenantAuthorityDecision.ChildCredential(acting),
            { } => new TenantAuthorityDecision.Denied(requiredScope),
            null when !AzoaClaims.IsChildCredential(principal) && PrincipalOwnTenantId(principal) == subjectTenantId => new TenantAuthorityDecision.Owner(subjectTenantId),
            null => new TenantAuthorityDecision.Denied(requiredScope),
        };
    }

    /// <summary>The tenant a key principal IS (its owning user), read from the token subject; never the act_as_tenant claim.</summary>
    private static Guid? PrincipalOwnTenantId(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst("UserId")?.Value
                  ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                  ?? principal.FindFirst("sub")?.Value;
        return Guid.TryParse(raw, out var id) && id != Guid.Empty ? id : null;
    }

    /// <summary>Stored-state authority: the subject is an active user with a live provisioning key (delegates to <see cref="TenantAuthority"/>).</summary>
    public static Task<AZOAResult<bool>> CheckStoredOwnerAsync(Guid tenantId, IUserStore users, IApiKeyStore apiKeys,
        DateTimeOffset now, CancellationToken ct = default)
        => TenantAuthority.CheckAsync(tenantId, users, apiKeys, now, ct);
}

/// <summary>Scope-only provisioning check used by today's scope-gated endpoints: it names no tenant and proves no tenant match; see Helpers/AGENTS.md §tenant-authority-resolver.</summary>
public static class ProvisioningScopeGate
{
    /// <summary>The scope value quoted in refusal text.</summary>
    public const string Scope = AzoaScopes.TenantProvision;

    /// <summary>True when the principal carries the provisioning scope; the subject tenant comes from the token, not from this check.</summary>
    public static bool HasProvisioningScope(ClaimsPrincipal principal) => principal.HasScope(AzoaScopes.TenantProvision);
}

/// <summary>Policy requirement: the caller holds <see cref="Role"/> in the tenant named by the <c>tenantId</c> route value.</summary>
public sealed record TenantRoleRequirement(string Role) : IAuthorizationRequirement;

/// <summary>Evaluates <see cref="TenantRoleRequirement"/> only through <see cref="ITenantAuthorityResolver"/>; the subject tenant is the explicit route value, never the token.</summary>
public sealed class TenantRoleAuthorizationHandler(ITenantAuthorityResolver resolver, IHttpContextAccessor accessor)
    : AuthorizationHandler<TenantRoleRequirement>
{
    /// <inheritdoc/>
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, TenantRoleRequirement requirement)
    {
        var raw = accessor.HttpContext?.GetRouteValue("tenantId")?.ToString();
        if (!Guid.TryParse(raw, out var tenantId)) return;
        var decision = await resolver.ResolveRoleAsync(context.User, tenantId, requirement.Role, accessor.HttpContext!.RequestAborted);
        if (decision is TenantAuthorityDecision.TenantRole) context.Succeed(requirement);
    }
}
