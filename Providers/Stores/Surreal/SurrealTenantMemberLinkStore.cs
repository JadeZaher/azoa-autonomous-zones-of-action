using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Signing;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;
using Audit = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLinkAudit;
using Handoff = AZOA.WebAPI.Persistence.SurrealDb.Models.MemberHandoff;
using Link = AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLink;
using Member = AZOA.WebAPI.Persistence.SurrealDb.Models.User;
using Rows = AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>Link rows, throttles, audit trail and the in-transaction guards of the two-phase link; see Services/Auth/AGENTS.md §member-link.</summary>
public sealed class SurrealTenantMemberLinkStore(ISurrealExecutor executor) : ITenantMemberLinkReader
{
    public const string RoleUser = TenantMemberLinkReads.RoleUser;
    /// <summary>Wrong confirmation codes a pending link tolerates before it is void.</summary>
    public const int MaxWrongCodes = 5;
    /// <summary>Audit reason on the row that records the unused provisioned child being retired by a link.</summary>
    public const string ChildRetiredUnused = "CHILD_RETIRED_UNUSED";
    private static string UserLink(Guid id) => TenantMemberLinkReads.UserLink(id);

    public Task<TenantMemberLinkInfo?> GetLiveBySubjectAsync(Guid tenantId, string externalSubject, CancellationToken ct = default)
        => TenantMemberLinkReads.LiveBySubjectAsync(executor, tenantId, externalSubject, ct);

    public Task<TenantMemberLinkInfo?> GetLiveByUserAsync(Guid tenantId, Guid userId, CancellationToken ct = default)
        => TenantMemberLinkReads.LiveByUserAsync(executor, tenantId, userId, ct);

    public async Task<bool> IsEligiblePersonAsync(Guid userId, CancellationToken ct)
        => await TenantMemberLinkReads.IsEligiblePersonAsync(executor, await executor.QuerySingleAsync<Member>(SurrealQuery<Member>.Key(userId.ToString("N")), ct), ct);

    /// <summary>
    /// Records of value, hold, payout or off-ramp activity for the provisioned child. Chain balances are read by the caller;
    /// see Services/Auth/AGENTS.md §member-link.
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
    /// Counts one attempt against <paramref name="key"/> by compare-and-set, so parallel callers cannot overshoot the cap.
    /// A window older than <paramref name="window"/> starts again at one. Returns false once the cap is spent.
    /// </summary>
    public async Task<bool> TryConsumeAttemptAsync(string key, int cap, TimeSpan window, CancellationToken ct)
    {
        // raw: expiry sweep so no permanent digest table accumulates; rows past the longest window carry no information.
        (await executor.ExecuteAsync(SurrealQuery.Of("DELETE tenant_member_link_throttle WHERE window_started_at < $_throttle_cutoff")
            .WithParam("_throttle_cutoff", DateTimeOffset.UtcNow.AddHours(-1)), ct)).EnsureAllOk();
        SurrealStatementException? lastConflict = null;
        for (var round = 0; round < MaxThrottleRounds; round++)
        {
            ct.ThrowIfCancellationRequested();
            if (round > 0) await Task.Delay(Random.Shared.Next(1, 5 + 10 * round), ct); // jittered backoff breaks the contending herd
            var now = DateTimeOffset.UtcNow;
            var row = await executor.QuerySingleAsync<Rows.TenantMemberLinkThrottle>(SurrealQuery<Rows.TenantMemberLinkThrottle>.Key(key), ct);
            if (row is null)
            {
                try
                {
                    (await executor.ExecuteAsync(SurrealWriter.Create(new Rows.TenantMemberLinkThrottle { Id = key, Attempts = 1, WindowStartedAt = now }), ct)).EnsureAllOk();
                    return true;
                }
                catch (SurrealStatementException error) when (IsContentionLoss(error.Message)) { lastConflict = error; continue; }
            }
            else
            {
                var fresh = now - row.WindowStartedAt >= window;
                if (!fresh && row.Attempts >= cap) return false;
                var next = fresh ? 1 : row.Attempts + 1;
                var started = fresh ? now : row.WindowStartedAt;
                try
                {
                    var response = await executor.ExecuteAsync(SurrealWriter.UpdateOnly<Rows.TenantMemberLinkThrottle>(key)
                        .Where(item => item.Attempts == row.Attempts && item.WindowStartedAt == row.WindowStartedAt)
                        .Set(item => item.Attempts, next).Set(item => item.WindowStartedAt, started).Build(), ct);
                    response.EnsureAllOk();
                    if (response.GetValues<Rows.TenantMemberLinkThrottle>(0).Any()) return true;
                }
                catch (SurrealStatementException error) when (IsContentionLoss(error.Message)) { lastConflict = error; }
            }
        }
        // Budget spent: a run that only ever lost CAS races fails closed (false); a run that ended on an engine conflict is a fault, not a lockout.
        return lastConflict is null ? false : throw lastConflict;
    }

    /// <summary>16 rounds covers the 14-way parallel guess test with margin; each round re-reads, so the cap itself is never overshot.</summary>
    private const int MaxThrottleRounds = 16;

    /// <summary>True only for a lost race: the unique-violation of a concurrent first create, or SurrealDB's retryable transaction conflict. Anything else must surface.</summary>
    public static bool IsContentionLoss(string message)
        => SurrealIdempotencyLedger.IsUniqueViolation(message) || SurrealTransientConflict.IsRetryableConflict(new Exception(message));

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

    /// <summary>Pending (approved, unconfirmed, not void) links for exactly this tenant and subject.</summary>
    public async Task<IReadOnlyList<Link>> PendingAsync(Guid tenantId, string subject, CancellationToken ct)
    {
        var tenant = UserLink(tenantId);
        return await executor.QueryAsync<Link>(SurrealQuery<Link>.From()
            .Where(row => row.TenantId == tenant && row.ExternalSubject == subject && row.RetiredAt == null && row.ConfirmedAt == null)
            .OrderByDescending(row => row.CreatedAt).Limit(20), ct);
    }

    /// <summary>One wrong code: counts against every pending link of the subject and voids those that reach the cap.</summary>
    public async Task RecordWrongCodeAsync(IReadOnlyList<Link> pending, CancellationToken ct)
    {
        foreach (var link in pending)
        {
            for (var round = 0; round < 6; round++)
            {
                var current = round == 0 ? link : await executor.QuerySingleAsync<Link>(SurrealQuery<Link>.Key(link.Id), ct);
                if (current is null || current.RetiredAt is not null || current.ConfirmedAt is not null) break;
                var failed = current.FailedConfirms + 1;
                var now = DateTimeOffset.UtcNow;
                var update = SurrealWriter.UpdateOnly<Link>(current.Id)
                    .Where(row => row.FailedConfirms == current.FailedConfirms && row.RetiredAt == null && row.ConfirmedAt == null);
                var built = failed >= MaxWrongCodes
                    ? update.Set(row => row.FailedConfirms, failed).Set(row => row.RetiredAt, now).Set(row => row.RetireKey, current.Id).Set(row => row.CodeDigest, "").Build()
                    : update.Set(row => row.FailedConfirms, failed).Build();
                var response = await executor.ExecuteAsync(built, ct);
                response.EnsureAllOk();
                if (response.GetValues<Link>(0).Any()) break;
            }
        }
    }

    /// <summary>
    /// Voids the pending (approved, unconfirmed) links of a subject; the new handoff that supersedes them runs this in its own save transaction.
    /// The subject and its child are left exactly as before.
    /// </summary>
    public static SurrealQuery VoidPendingStatement(Guid tenantId, string subject, DateTimeOffset now)
        // raw: set-based void of the subject's pending rows, each taking its own id as retire key, inside the handoff save transaction.
        => SurrealQuery.Of("UPDATE tenant_member_link SET retired_at = $_void_now, retire_key = record::id(id), code_digest = '' WHERE tenant_id = $_void_tenant AND external_subject = $_void_subject AND retired_at = NONE AND confirmed_at = NONE")
            .WithParam("_void_now", now).WithParam("_void_tenant", UserLink(tenantId)).WithParam("_void_subject", subject);

    /// <summary>
    /// Reactivates the empty child a retired link replaced, so a new handoff can start from the pre-link state.
    /// Only when the subject's latest link row is retired, names exactly this child and records that the link itself retired it.
    /// </summary>
    public async Task RestoreRetiredChildAsync(Guid tenantId, string subject, Guid childId, CancellationToken ct)
    {
        var tenant = UserLink(tenantId);
        var child = UserLink(childId);
        var history = await executor.QueryAsync<Link>(SurrealQuery<Link>.From()
            .Where(row => row.TenantId == tenant && row.ExternalSubject == subject && row.ConfirmedAt != null).OrderByDescending(row => row.CreatedAt).Limit(1), ct);
        if (history.Count != 1 || history[0].RetiredAt is null || !history[0].ChildRetiredByLink || history[0].RetiredChildUserId != child) return;
        var response = await executor.ExecuteAsync(SurrealWriter.UpdateOnly<Member>(childId.ToString("N"))
            .Where(row => !row.IsActive && row.OwnerTenantId == tenant && row.ExternalUserId == subject && row.AuthNotBefore == null)
            .Set(row => row.IsActive, true).Build(), ct);
        response.EnsureAllOk();
    }

    /// <summary>
    /// Phase one, in one transaction under the person's fresh credential: consume the handoff (compare-and-set) and write a PENDING link
    /// holding only the code digest and the person's approval authority. Nothing resolves, no grant exists and the child is untouched.
    /// </summary>
    public async Task<bool> ApprovePendingAsync(SigningCredentialWitness credential, Handoff handoff, MemberHandoffDescriptor descriptor,
        string subject, Guid linkId, string codeDigest, DateTimeOffset codeExpiresAt, string authorityJson, DateTimeOffset now, CancellationToken ct)
    {
        var guards = SigningAuthorityFence.ForRunAdmission(credential, "link_approve");
        if (guards is null) return false;
        var userId = credential.ActorUserId;
        var requestId = descriptor.RequestId.ToString("N");
        var link = new Link
        {
            Id = linkId.ToString("N"), TenantId = UserLink(descriptor.TenantId), ExternalSubject = subject, UserId = UserLink(userId),
            RetiredChildUserId = UserLink(descriptor.TargetUserId), CreatedByHandoffId = requestId, CreatedAt = now,
            RetireKey = linkId.ToString("N"), CodeDigest = codeDigest, CodeExpiresAt = codeExpiresAt, ApprovalAuthorityJson = authorityJson,
        };
        var statements = new List<SurrealQuery> { SurrealQuery.Of("BEGIN") };
        statements.AddRange(guards);
        statements.AddRange(HandoffAndPersonGuards(handoff, descriptor, userId, credential.AuthNotBefore, now, "link_approve_"));
        statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(link), "link_pending_create"));
        statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(NewAudit("pending", descriptor.TenantId, subject, userId,
            UserLink(userId), descriptor.RequestId, null)), "link_pending_audit"));
        statements.Add(SurrealQuery.Of("COMMIT"));
        (await executor.ExecuteAsync(SurrealQuery.Combine(statements.ToArray()), ct)).EnsureAllOk();
        return true;
    }

    /// <summary>
    /// Phase two statements, appended to the grant transaction run under the person's stored approval authority: the pending row becomes
    /// live by compare-and-set on its code digest, the person is re-locked (and re-checked as no tenant owner), the empty child is retired
    /// and its invites spent. Any failed guard throws a HANDOFF_ marker and rolls the grant back too.
    /// </summary>
    public static IReadOnlyList<SurrealQuery> ConfirmStatements(Link pending, MemberHandoffDescriptor descriptor, Guid userId,
        string subject, DateTimeOffset? userWatermark, DateTimeOffset now)
    {
        var tenant = UserLink(descriptor.TenantId);
        var child = descriptor.TargetUserId.ToString("N");
        var personId = userId.ToString("N");
        var personRecord = UserLink(userId);
        return
        [
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Link>(pending.Id)
                .Where(row => row.RetiredAt == null && row.ConfirmedAt == null && row.TenantId == tenant && row.ExternalSubject == subject
                    && row.UserId == personRecord && row.CodeDigest == pending.CodeDigest)
                .Set(row => row.ConfirmedAt, now).Set(row => row.RetireKey, "").Set(row => row.CodeDigest, "")
                .Set(row => row.ChildRetiredByLink, true).Build(), "link_confirm", "_link_confirm"),
            SurrealGeneratedStatementScope.RequireResult("_link_confirm", "HANDOFF_LINK_CHANGED"),
            // raw: the code lifetime is judged by database time inside the confirming transaction.
            SurrealQuery.Of("IF $_link_code_expires <= time::now() { THROW 'HANDOFF_LINK_CHANGED' }")
                .WithParam("_link_code_expires", pending.CodeExpiresAt ?? DateTimeOffset.UnixEpoch),
            SurrealGeneratedStatementScope.Assign(PersonLock(personId, userWatermark), "link_confirm_person", "_link_confirm_person"),
            SurrealGeneratedStatementScope.RequireResult("_link_confirm_person", "HANDOFF_LINK_PERSON_CHANGED"),
            // raw: a person who became a tenant owner (live tenant key or provisioned children) after approval cannot be confirmed.
            SurrealQuery.Of("""
                IF array::len((SELECT id FROM api_key WHERE user_id = type::record('user', $_link_owner_person) AND is_active = true
                    AND revoked_at = NONE AND string::contains(array::join(scopes, ','), 'tenant:'))) > 0
                    OR array::len((SELECT id FROM user WHERE owner_tenant_id = type::record('user', $_link_owner_person) LIMIT 1)) > 0
                    { THROW 'HANDOFF_LINK_PERSON_CHANGED' }
                """).WithParam("_link_owner_person", personId),
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Member>(child)
                .Where(row => row.IsActive && row.OwnerTenantId == tenant && row.ExternalUserId == subject && row.AuthNotBefore == null)
                .Set(row => row.IsActive, false).Build(), "link_child", "_link_child"),
            SurrealGeneratedStatementScope.RequireResult("_link_child", "HANDOFF_LINK_CHILD_CHANGED"),
            // raw: spends every live invitation for the child in the same transaction that makes the link live.
            SurrealQuery.Of("UPDATE wallet_auth_claim_token SET consumed_at = $_link_invite_now WHERE target_user_id = type::record('user', $_link_invite_child) AND tenant_id = type::record('user', $_link_invite_tenant) AND consumed_at = NONE")
                .WithParam("_link_invite_now", now).WithParam("_link_invite_child", child).WithParam("_link_invite_tenant", descriptor.TenantId.ToString("N")),
            // The retirement of the unused child is its own audit row (user = the child), so it is findable apart from the link.
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(NewAudit("retired", descriptor.TenantId, subject, descriptor.TargetUserId,
                UserLink(descriptor.TenantId), descriptor.RequestId, ChildRetiredUnused)), "link_child_audit"),
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(NewAudit("created", descriptor.TenantId, subject, userId,
                UserLink(descriptor.TenantId), descriptor.RequestId, null)), "link_audit"),
        ];
    }

    private static SurrealQuery PersonLock(string personId, DateTimeOffset? watermark)
        => SurrealWriter.UpdateOnly<Member>(personId)
            .Where(row => row.IsActive && row.OwnerTenantId == null && row.ExternalUserId == null && row.DappRole == RoleUser && row.AuthNotBefore == watermark)
            .Set(row => row.IsActive, true).Build();

    private static IReadOnlyList<SurrealQuery> HandoffAndPersonGuards(Handoff handoff, MemberHandoffDescriptor descriptor, Guid userId,
        DateTimeOffset? watermark, DateTimeOffset now, string scope)
    {
        var requestId = descriptor.RequestId.ToString("N");
        return
        [
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Handoff>(requestId)
                .Where(row => row.Version == handoff.Version && row.Status == "pending" && row.Descriptor == handoff.Descriptor
                    && row.TokenDigest == handoff.TokenDigest && row.TargetUserId == handoff.TargetUserId && row.TenantId == handoff.TenantId)
                .Set(row => row.Status, "approved").Set(row => row.Version, handoff.Version + 1).Set(row => row.UpdatedAt, now).Build(),
                scope + "handoff", "_" + scope + "handoff"),
            SurrealGeneratedStatementScope.RequireResult("_" + scope + "handoff", "HANDOFF_LINK_CHANGED"),
            // raw: handoff expiry is judged by database time inside the consuming transaction.
            SurrealQuery.Of("IF $_link_handoff_expires <= time::now() { THROW 'HANDOFF_LINK_CHANGED' }")
                .WithParam("_link_handoff_expires", descriptor.ExpiresAt),
            SurrealGeneratedStatementScope.Assign(PersonLock(userId.ToString("N"), watermark), scope + "person", "_" + scope + "person"),
            SurrealGeneratedStatementScope.RequireResult("_" + scope + "person", "HANDOFF_LINK_PERSON_CHANGED"),
        ];
    }

    /// <summary>Soft-retires a live link and records it, for the relinquish transaction.</summary>
    public static IReadOnlyList<SurrealQuery> RetireStatements(TenantMemberLinkInfo info, DateTimeOffset now)
    {
        var id = info.LinkId.ToString("N");
        return
        [
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Link>(id)
                .Where(row => row.RetiredAt == null && row.ConfirmedAt != null && row.ExternalSubject == info.ExternalSubject)
                .Set(row => row.RetiredAt, now).Set(row => row.RetireKey, id).Build(), "link_retire", "_link_retire"),
            SurrealGeneratedStatementScope.RequireResult("_link_retire", "CONSENT_LIFECYCLE_CHANGED"),
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(NewAudit("retired", info.TenantId, info.ExternalSubject, info.UserId,
                UserLink(info.TenantId), info.CreatedByHandoffId, "RELINQUISHED")), "link_retire_audit"),
        ];
    }
}
