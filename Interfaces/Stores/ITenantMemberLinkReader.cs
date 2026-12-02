using AZOA.WebAPI.Models;

namespace AZOA.WebAPI.Interfaces.Stores;

/// <summary>Reads the live link from a tenant's external subject to an existing node user; see Services/Auth/AGENTS.md §member-link.</summary>
public interface ITenantMemberLinkReader
{
    /// <summary>The single live link for the subject, or null when none (a retired link never resolves).</summary>
    Task<TenantMemberLinkInfo?> GetLiveBySubjectAsync(Guid tenantId, string externalSubject, CancellationToken ct = default);

    /// <summary>The single live link this user holds with the tenant, or null.</summary>
    Task<TenantMemberLinkInfo?> GetLiveByUserAsync(Guid tenantId, Guid userId, CancellationToken ct = default);
}
