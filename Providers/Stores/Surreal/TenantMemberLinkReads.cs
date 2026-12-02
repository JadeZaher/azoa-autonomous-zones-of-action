using AZOA.WebAPI.Models;
using AZOA.WebAPI.Services.Admin;
using SurrealForge.Client;
using SurrealForge.Client.Query;
using Audit = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLinkAudit;
using Link = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLink;
using Member = AZOA.WebAPI.Persistence.SurrealDb.Models.User;
using Rows = AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>Shared link reads and the person-eligibility rules; a pending (unconfirmed) link is absent everywhere here.</summary>
public static class TenantMemberLinkReads
{
    public const string RoleUser = "dapp:user";
    public static string UserLink(Guid id) => "user:" + id.ToString("N");

    public static async Task<TenantMemberLinkInfo?> LiveBySubjectAsync(ISurrealExecutor executor, Guid tenantId, string subject, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(subject)) return null;
        var tenant = UserLink(tenantId);
        var rows = await executor.QueryAsync<Link>(SurrealQuery<Link>.From()
            .Where(row => row.TenantId == tenant && row.ExternalSubject == subject && row.RetiredAt == null && row.ConfirmedAt != null).Limit(2), ct);
        return rows.Count == 1 ? Info(rows[0]) : rows.Count == 0 ? null
            : throw new InvalidOperationException("A tenant subject resolved to more than one live link.");
    }

    public static async Task<TenantMemberLinkInfo?> LiveByUserAsync(ISurrealExecutor executor, Guid tenantId, Guid userId, CancellationToken ct)
    {
        var tenant = UserLink(tenantId);
        var user = UserLink(userId);
        var rows = await executor.QueryAsync<Link>(SurrealQuery<Link>.From()
            .Where(row => row.TenantId == tenant && row.UserId == user && row.RetiredAt == null && row.ConfirmedAt != null).Limit(2), ct);
        return rows.Count == 1 ? Info(rows[0]) : rows.Count == 0 ? null
            : throw new InvalidOperationException("A tenant user held more than one live link.");
    }

    /// <summary>True when the user holds a live tenant API key or has provisioned children: a tenant owner is never a member.</summary>
    public static async Task<bool> IsTenantOwnerAsync(ISurrealExecutor executor, Guid userId, CancellationToken ct)
    {
        var link = UserLink(userId);
        var keys = await executor.QueryAsync<Rows.ApiKey>(
            SurrealQuery<Rows.ApiKey>.From().Where(row => row.UserId == link && row.IsActive && row.RevokedAt == null), ct);
        if (keys.Any(key => (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow)
            && key.Scopes.Any(scope => scope.StartsWith("tenant:", StringComparison.Ordinal)))) return true;
        return (await executor.QueryAsync<Member>(SurrealQuery<Member>.From().Where(row => row.OwnerTenantId == link).Limit(1), ct)).Count > 0;
    }

    /// <summary>
    /// A person may be (and stay) linked only while active, plain role, not the node operator, not a tenant owner
    /// and never correlated to a tenant as that tenant's provisioned or claimed child.
    /// </summary>
    public static async Task<bool> IsEligiblePersonAsync(ISurrealExecutor executor, Member? person, CancellationToken ct)
    {
        if (person is not { IsActive: true, OwnerTenantId: null, ExternalUserId: null } || person.DappRole != RoleUser) return false;
        if (!Guid.TryParseExact(person.Id, "N", out var id) || id == NodeOperatorIdentity.UserId) return false;
        return !await IsTenantOwnerAsync(executor, id, ct);
    }

    /// <summary>Retires a link whose person stopped being eligible and audits it once (the retire is the once).</summary>
    public static async Task RetireIneligibleAsync(ISurrealExecutor executor, TenantMemberLinkInfo info, CancellationToken ct)
    {
        var id = info.LinkId.ToString("N");
        var now = DateTimeOffset.UtcNow;
        var statements = new List<SurrealQuery>
        {
            SurrealQuery.Of("BEGIN"),
            Core.Surreal.SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Link>(id)
                .Where(row => row.RetiredAt == null && row.ConfirmedAt != null)
                .Set(row => row.RetiredAt, now).Set(row => row.RetireKey, id).Build(), "link_ineligible", "_link_ineligible"),
            Core.Surreal.SurrealGeneratedStatementScope.RequireResult("_link_ineligible", "CONSENT_LIFECYCLE_CHANGED"),
            Core.Surreal.SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(new Audit
            {
                Id = Guid.NewGuid().ToString("N"), Action = "retired", TenantId = UserLink(info.TenantId), ExternalSubject = info.ExternalSubject,
                UserId = UserLink(info.UserId), Actor = "system", HandoffId = info.CreatedByHandoffId.ToString("N"),
                ReasonCode = "LINKED_PERSON_INELIGIBLE", OccurredAt = now,
            }), "link_ineligible_audit"),
            SurrealQuery.Of("COMMIT"),
        };
        try { (await executor.ExecuteAsync(SurrealQuery.Combine(statements.ToArray()), ct)).EnsureAllOk(); }
        catch (SurrealStatementException exception) when (exception.Message.Contains("CONSENT_LIFECYCLE_CHANGED", StringComparison.Ordinal)) { }
    }

    public static TenantMemberLinkInfo Info(Link row) => new(Guid.ParseExact(SurrealRecordGuid.BareId(row.Id), "N"),
        Guid.ParseExact(row.TenantId["user:".Length..], "N"), row.ExternalSubject, Guid.ParseExact(row.UserId["user:".Length..], "N"),
        row.RetiredChildUserId is { } child ? Guid.ParseExact(child["user:".Length..], "N") : null,
        Guid.ParseExact(row.CreatedByHandoffId, "N"), row.CreatedAt);
}
