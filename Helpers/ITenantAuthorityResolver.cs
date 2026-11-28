using System.Security.Claims;

namespace AZOA.WebAPI.Helpers;

/// <summary>Closed outcome of a tenant caller-authority check; a later delegated-grant case is added as another nested record.</summary>
public abstract record TenantAuthorityDecision
{
    private TenantAuthorityDecision()
    {
    }

    /// <summary>True when the caller may act as the subject tenant.</summary>
    public bool IsGranted => this is Owner or ChildCredential;

    /// <summary>The principal holds the required scope and its own tenant (token subject) equals the explicit subject; stored-state liveness is a separate check.</summary>
    public sealed record Owner(Guid TenantId) : TenantAuthorityDecision;

    /// <summary>The caller is a tenant-minted child credential whose act_as_tenant equals the subject; the delegated-credential gate has already run.</summary>
    public sealed record ChildCredential(Guid ActingTenantId) : TenantAuthorityDecision;

    /// <summary>The caller may not act as the subject tenant; <paramref name="RequiredScope"/> is the scope that was demanded.</summary>
    public sealed record Denied(string RequiredScope) : TenantAuthorityDecision;
}

/// <summary>The tenant-checking entry point for new callers: decides whether a principal may act for an explicit subject tenant. Today's endpoints are scope-gated instead (<see cref="ProvisioningScopeGate"/>); see Helpers/AGENTS.md §tenant-authority-resolver.</summary>
public interface ITenantAuthorityResolver
{
    /// <summary>Resolves caller authority over <paramref name="subjectTenantId"/>; the subject is always explicit, never read from the token.</summary>
    Task<TenantAuthorityDecision> ResolveAsync(ClaimsPrincipal principal, Guid subjectTenantId, string requiredScope,
        CancellationToken ct = default);
}
