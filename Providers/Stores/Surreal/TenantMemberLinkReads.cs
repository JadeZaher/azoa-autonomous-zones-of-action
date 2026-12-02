using AZOA.WebAPI.Models;
using SurrealForge.Client.Query;
using Link = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLink;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>Shared live-link reads; the one place a link row becomes a <see cref="TenantMemberLinkInfo"/>.</summary>
public static class TenantMemberLinkReads
{
    public static string UserLink(Guid id) => "user:" + id.ToString("N");

    public static async Task<TenantMemberLinkInfo?> LiveBySubjectAsync(ISurrealExecutor executor, Guid tenantId, string subject, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(subject)) return null;
        var tenant = UserLink(tenantId);
        var rows = await executor.QueryAsync<Link>(SurrealQuery<Link>.From()
            .Where(row => row.TenantId == tenant && row.ExternalSubject == subject && row.RetiredAt == null).Limit(2), ct);
        return rows.Count == 1 ? Info(rows[0]) : rows.Count == 0 ? null
            : throw new InvalidOperationException("A tenant subject resolved to more than one live link.");
    }

    public static async Task<TenantMemberLinkInfo?> LiveByUserAsync(ISurrealExecutor executor, Guid tenantId, Guid userId, CancellationToken ct)
    {
        var tenant = UserLink(tenantId);
        var user = UserLink(userId);
        var rows = await executor.QueryAsync<Link>(SurrealQuery<Link>.From()
            .Where(row => row.TenantId == tenant && row.UserId == user && row.RetiredAt == null).Limit(2), ct);
        return rows.Count == 1 ? Info(rows[0]) : rows.Count == 0 ? null
            : throw new InvalidOperationException("A tenant user held more than one live link.");
    }

    public static TenantMemberLinkInfo Info(Link row) => new(Guid.ParseExact(SurrealRecordGuid.BareId(row.Id), "N"),
        Guid.ParseExact(row.TenantId["user:".Length..], "N"), row.ExternalSubject, Guid.ParseExact(row.UserId["user:".Length..], "N"),
        row.RetiredChildUserId is { } child ? Guid.ParseExact(child["user:".Length..], "N") : null,
        Guid.ParseExact(row.CreatedByHandoffId, "N"), row.CreatedAt);
}
