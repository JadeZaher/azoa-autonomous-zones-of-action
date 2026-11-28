using System.Security.Claims;

namespace AZOA.WebAPI.Helpers;

/// <summary>Closed outcome of a tenant caller-authority check; a later delegated-grant case is added as another nested record.</summary>
public abstract record TenantAuthorityDecision
{
    private TenantAuthorityDecision()
    {
    }

    /// <summary>True when the caller may act as the subject tenant.</summary>
    public bool IsGranted => this is Owner or ChildCredential or TenantRole;

    /// <summary>The principal holds the required scope and its own tenant (token subject) equals the explicit subject; stored-state liveness is a separate check.</summary>
    public sealed record Owner(Guid TenantId) : TenantAuthorityDecision;

    /// <summary>The caller is a tenant-minted child credential whose act_as_tenant equals the subject; the delegated-credential gate has already run.</summary>
    public sealed record ChildCredential(Guid ActingTenantId) : TenantAuthorityDecision;

    /// <summary>A first-party login subject holds <paramref name="Role"/> in an active tenant membership for the explicit subject tenant; never an API key or child credential.</summary>
    public sealed record TenantRole(Guid TenantId, string Role) : TenantAuthorityDecision;

    /// <summary>The caller may not act as the subject tenant; <paramref name="RequiredScope"/> is the scope that was demanded.</summary>
    public sealed record Denied(string RequiredScope) : TenantAuthorityDecision;
}

/// <summary>The tenant-checking entry point for new callers: decides whether a principal may act for an explicit subject tenant. Today's endpoints are scope-gated instead (<see cref="ProvisioningScopeGate"/>); see Helpers/AGENTS.md §tenant-authority-resolver.</summary>
public interface ITenantAuthorityResolver
{
    /// <summary>Resolves caller authority over <paramref name="subjectTenantId"/>; the subject is always explicit, never read from the token.</summary>
    Task<TenantAuthorityDecision> ResolveAsync(ClaimsPrincipal principal, Guid subjectTenantId, string requiredScope,
        CancellationToken ct = default);

    /// <summary>Resolves whether a first-party login subject holds <paramref name="requiredRole"/> in the explicit subject tenant at this moment.</summary>
    Task<TenantAuthorityDecision> ResolveRoleAsync(ClaimsPrincipal principal, Guid subjectTenantId, string requiredRole,
        CancellationToken ct = default);
}

/// <summary>Stored tenant-role lookup behind <see cref="ITenantAuthorityResolver.ResolveRoleAsync"/>; implemented by the membership store.</summary>
public interface ITenantRoleDirectory
{
    /// <summary>Roles of an ACTIVE membership of <paramref name="userId"/> in <paramref name="tenantId"/>; null when there is none.</summary>
    Task<IReadOnlyList<string>?> GetActiveRolesAsync(Guid tenantId, Guid userId, CancellationToken ct);
}
