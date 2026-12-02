using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using SurrealForge.Client.Query;
using Audit = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLinkAudit;
using Handoff = AZOA.WebAPI.Persistence.SurrealDb.Models.MemberHandoff;
using Link = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLink;
using Member = AZOA.WebAPI.Persistence.SurrealDb.Models.User;
using Rows = AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>Link rows, their audit trail and the in-transaction guards of the link approval; see Services/Auth/AGENTS.md §member-link.</summary>
public sealed class SurrealTenantMemberLinkStore(ISurrealExecutor executor) : ITenantMemberLinkReader
{
    public const string RoleUser = "dapp:user";
    private static string UserLink(Guid id) => TenantMemberLinkReads.UserLink(id);

    public Task<TenantMemberLinkInfo?> GetLiveBySubjectAsync(Guid tenantId, string externalSubject, CancellationToken ct = default)
        => TenantMemberLinkReads.LiveBySubjectAsync(executor, tenantId, externalSubject, ct);

    public Task<TenantMemberLinkInfo?> GetLiveByUserAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => TenantMemberLinkReads.LiveByUserAsync(executor, tenantId, userId, ct);

    /// <summary>True when the user holds a live tenant API key or has provisioned children: a tenant owner is never a member.</summary>
    public async Task<bool> IsTenantOwnerAsync(Guid userId, CancellationToken ct)
    {
        var link = UserLink(userId);
        var keys = await executor.QueryAsync<Rows.ApiKey>(
            SurrealQuery<Rows.ApiKey>.From().Where(row => row.UserId == link && row.IsActive && row.RevokedAt == null), ct);
        if (keys.Any(key => (key.ExpiresAt is null || key.ExpiresAt > DateTimeOffset.UtcNow)
            && key.Scopes.Any(scope => scope.StartsWith("tenant:", StringComparison.Ordinal)))) return true;
        return (await executor.QueryAsync<Member>(SurrealQuery<Member>.From().Where(row => row.OwnerTenantId == link).Limit(1), ct)).Count > 0;
    }

    /// <summary>
    /// Records of value, hold, payout or off-ramp activity for the provisioned child. Chain balances are read by the caller;
    /// see Services/Auth/AGENTS.md §member-link-empty-child.
    /// </summary>
    public async Task<bool> ChildHasRecordedStateAsync(Guid childId, CancellationToken ct)
    {
        var record = UserLink(childId);
        var bare = childId.ToString("N");
        if ((await executor.QueryAsync<Rows.OnRampLot>(SurrealQuery<Rows.OnRampLot>.From()
                .Where(row => row.SubjectUserId == record).Limit(1), ct)).Count > 0) return true;
        if ((await executor.QueryAsync<Rows.FiatPayout>(SurrealQuery<Rows.FiatPayout>.From()
                .Where(row => row.SubjectUserId == record).Limit(1), ct)).Count > 0) return true;
        if ((await executor.QueryAsync<Rows.FiatPayoutRequestFence>(SurrealQuery<Rows.FiatPayoutRequestFence>.From()
                .Where(row => row.SubjectUserId == record || row.SubjectUserId == bare).Limit(1), ct)).Count > 0) return true;
        if ((await executor.QueryAsync<Rows.HoldLedger>(SurrealQuery<Rows.HoldLedger>.From()
                .Where(row => row.OwnerUserId == bare || row.OwnerUserId == record || row.BeneficiaryUserId == record || row.FunderUserId == record).Limit(1), ct)).Count > 0) return true;
        if ((await executor.QueryAsync<Rows.HoldCommand>(SurrealQuery<Rows.HoldCommand>.From()
                .Where(row => row.ActorUserId == bare || row.ActorUserId == record || row.RecipientUserId == bare || row.RecipientUserId == record).Limit(1), ct)).Count > 0) return true;
        return (await executor.QueryAsync<Rows.NftOwnership>(SurrealQuery<Rows.NftOwnership>.From()
            .Where(row => row.UserId == record).Limit(1), ct)).Count > 0;
    }

    /// <summary>
    /// Reactivates the empty child a retired link replaced, so a new handoff can start from the pre-link state.
    /// Only when the subject's latest link row is retired and names exactly this child; nothing else can touch an inactive child.
    /// </summary>
    public async Task RestoreRetiredChildAsync(Guid tenantId, string subject, Guid childId, CancellationToken ct)
    {
        var tenant = UserLink(tenantId);
        var child = UserLink(childId);
        var history = await executor.QueryAsync<Link>(SurrealQuery<Link>.From()
            .Where(row => row.TenantId == tenant && row.ExternalSubject == subject).OrderByDescending(row => row.CreatedAt).Limit(1), ct);
        if (history.Count != 1 || history[0].RetiredAt is null || history[0].RetiredChildUserId != child) return;
        var response = await executor.ExecuteAsync(SurrealWriter.UpdateOnly<Member>(childId.ToString("N"))
            .Where(row => !row.IsActive && row.OwnerTenantId == tenant && row.ExternalUserId == subject && row.AuthNotBefore == null)
            .Set(row => row.IsActive, true).Build(), ct);
        response.EnsureAllOk();
    }

    public async Task<int> FailedSignInsAsync(Guid handoffId, CancellationToken ct)
    {
        var id = handoffId.ToString("N");
        return (await executor.QueryAsync<Audit>(SurrealQuery<Audit>.From()
            .Where(row => row.HandoffId == id && row.Action == "sign_in_failed").Limit(100), ct)).Count;
    }

    public async Task AuditAsync(string action, Guid tenantId, string subject, Guid? userId, string actor, Guid? handoffId, string? reason, CancellationToken ct)
    {
        var response = await executor.ExecuteAsync(SurrealWriter.Create(NewAudit(action, tenantId, subject, userId, actor, handoffId, reason)), ct);
        response.EnsureAllOk();
    }

    public static Audit NewAudit(string action, Guid tenantId, string subject, Guid? userId, string actor, Guid? handoffId, string? reason)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"), Action = action, TenantId = UserLink(tenantId), ExternalSubject = subject,
            UserId = userId is { } user ? UserLink(user) : null, Actor = actor, HandoffId = handoffId?.ToString("N"),
            ReasonCode = reason, OccurredAt = DateTimeOffset.UtcNow,
        };

    /// <summary>
    /// The statements that make the approval atomic with the grant: consume the handoff (compare-and-set), spend the invite,
    /// re-lock the person, retire the empty child and write the link. Each throws a HANDOFF_ marker to roll the transaction back.
    /// </summary>
    public static IReadOnlyList<SurrealQuery> ApprovalStatements(Handoff handoff, MemberHandoffDescriptor descriptor,
        Guid userId, string subject, DateTimeOffset? userWatermark, Guid linkId, DateTimeOffset now)
    {
        var tenant = UserLink(descriptor.TenantId);
        var child = descriptor.TargetUserId.ToString("N");
        var requestId = descriptor.RequestId.ToString("N");
        var link = new Link
        {
            Id = linkId.ToString("N"), TenantId = tenant, ExternalSubject = subject, UserId = UserLink(userId),
            RetiredChildUserId = UserLink(descriptor.TargetUserId), CreatedByHandoffId = requestId, CreatedAt = now,
        };
        return
        [
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Handoff>(requestId)
                .Where(row => row.Version == handoff.Version && row.Status == "pending" && row.Descriptor == handoff.Descriptor
                    && row.TokenDigest == handoff.TokenDigest && row.TargetUserId == handoff.TargetUserId && row.TenantId == handoff.TenantId)
                .Set(row => row.Status, "approved").Set(row => row.Version, handoff.Version + 1).Set(row => row.UpdatedAt, now).Build(),
                "link_handoff", "_link_handoff"),
            SurrealGeneratedStatementScope.RequireResult("_link_handoff", "HANDOFF_LINK_CHANGED"),
            // raw: handoff expiry is judged by database time inside the consuming transaction.
            SurrealQuery.Of("IF $_link_handoff_expires <= time::now() { THROW 'HANDOFF_LINK_CHANGED' }")
                .WithParam("_link_handoff_expires", descriptor.ExpiresAt),
            // raw: spends every live invitation for the child in the same transaction that consumes the handoff.
            SurrealQuery.Of("UPDATE wallet_auth_claim_token SET consumed_at = $_link_invite_now WHERE target_user_id = type::record('user', $_link_invite_child) AND tenant_id = type::record('user', $_link_invite_tenant) AND consumed_at = NONE")
                .WithParam("_link_invite_now", now).WithParam("_link_invite_child", child).WithParam("_link_invite_tenant", descriptor.TenantId.ToString("N")),
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Member>(userId.ToString("N"))
                .Where(row => row.IsActive && row.OwnerTenantId == null && row.DappRole == RoleUser && row.AuthNotBefore == userWatermark)
                .Set(row => row.IsActive, true).Build(), "link_person", "_link_person"),
            SurrealGeneratedStatementScope.RequireResult("_link_person", "HANDOFF_LINK_PERSON_CHANGED"),
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Member>(child)
                .Where(row => row.IsActive && row.OwnerTenantId == tenant && row.ExternalUserId == subject && row.AuthNotBefore == null)
                .Set(row => row.IsActive, false).Build(), "link_child", "_link_child"),
            SurrealGeneratedStatementScope.RequireResult("_link_child", "HANDOFF_LINK_CHILD_CHANGED"),
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(link), "link_create"),
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(NewAudit("created", descriptor.TenantId, subject, userId,
                UserLink(userId), descriptor.RequestId, null)), "link_audit"),
        ];
    }

    /// <summary>Soft-retires a live link and records it, for the relinquish transaction.</summary>
    public static IReadOnlyList<SurrealQuery> RetireStatements(TenantMemberLinkInfo info, DateTimeOffset now)
    {
        var id = info.LinkId.ToString("N");
        return
        [
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Link>(id)
                .Where(row => row.RetiredAt == null && row.ExternalSubject == info.ExternalSubject)
                .Set(row => row.RetiredAt, now).Set(row => row.RetireKey, id).Build(), "link_retire", "_link_retire"),
            SurrealGeneratedStatementScope.RequireResult("_link_retire", "CONSENT_LIFECYCLE_CHANGED"),
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(NewAudit("retired", info.TenantId, info.ExternalSubject, info.UserId,
                UserLink(info.TenantId), info.CreatedByHandoffId, "RELINQUISHED")), "link_retire_audit"),
        ];
    }
}
