using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Signing;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;
using Grant = AZOA.WebAPI.Persistence.SurrealDb.Models.ConsentGrant;
using User = AZOA.WebAPI.Persistence.SurrealDb.Models.User;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

public sealed partial class SurrealConsentLifecycleStore
{
    private const string RelinquishDetail = "relinquished by tenant";
    private const string IneligibleDetail = "link retired: the person is no longer eligible";
    private const string RelinquishableOrigin = "UserExplicit";

    /// <summary>Revokes every live UserExplicit grant from the tenant's claimed member to that tenant; see Services/Consent/AGENTS.md §relinquish.</summary>
    public async Task<AZOAResult<ConsentRelinquishReceipt>> RelinquishAsync(Guid tenantId, string externalUserId,
        SigningConsentWitness authority, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || authority.Credential.ActorUserId != tenantId || authority.Credential.TenantId is not null
            || string.IsNullOrWhiteSpace(externalUserId) || externalUserId.Trim().Length > 128 || externalUserId.Any(char.IsControl))
            return AZOAResult<ConsentRelinquishReceipt>.FailureWithCode("Current tenant authority and a bounded external user id are required.", AzoaErrorCodes.Forbidden);
        var guards = SigningAuthorityFence.ForConsent(authority, [AzoaScopes.TenantProvision], "consent_relinquish");
        if (guards is null)
            return AZOAResult<ConsentRelinquishReceipt>.FailureWithCode("Current tenant authority is required.", AzoaErrorCodes.Forbidden);
        var external = externalUserId.Trim();
        // A linked person is the member for their subject: relinquishing also retires the link (the person keeps their account).
        var live = await TenantMemberLinkReads.LiveBySubjectAsync(executor, tenantId, external, ct);
        var memberId = live?.UserId ?? TenantChildCorrelation.DeterministicUserId(tenantId, external);
        if (live is null)
        {
            var member = await executor.QuerySingleAsync<User>(SurrealQuery<User>.Key(memberId.ToString("N")), ct);
            var owner = member is null ? null : SurrealRecordGuid.ParseOptional(member.OwnerTenantId);
            if (member is null || member.ExternalUserId != external
                || !TenantChildCorrelation.IsCorrelated(memberId, owner, member.ExternalUserId, member.AuthNotBefore is not null, tenantId))
                return AZOAResult<ConsentRelinquishReceipt>.FailureWithCode("No member for that external user id.", AzoaErrorCodes.NotFound);
            // Still tenant-linked: revoking the implied Participation grant here would strand the open membership; offboarding owns that.
            if (owner is not null)
                return AZOAResult<ConsentRelinquishReceipt>.FailureWithCode(
                    "This member is still custodial; end the tenant's participation with DELETE /api/tenant/consent/provisioned instead.",
                    ConsentRelinquishErrors.MemberStillCustodialCode);
        }
        var grantor = SurrealLink.ToLink("user", memberId.ToString("N"))!;
        var tenant = SurrealLink.ToLink("user", tenantId.ToString("N"))!;
        var selection = SurrealQuery<Grant>.From()
            .Where(row => row.GrantorUserId == grantor && row.TenantId == tenant && row.Origin == RelinquishableOrigin && row.RevokedAt == null)
            .OrderBy(row => row.Id);
        var grants = await executor.QueryAsync<Grant>(selection, ct);
        if (grants.Any(row => row.Version is < 0 or long.MaxValue))
            return AZOAResult<ConsentRelinquishReceipt>.FailureWithCode("A consent grant version cannot advance.", AzoaErrorCodes.Conflict);
        var now = DateTimeOffset.UtcNow;
        var receipt = new ConsentRelinquishReceipt(tenantId, external, now, grants.Count,
            grants.Select(row => SurrealRecordGuid.Parse(row.Id)).ToArray());
        var authorityJson = CanonicalJson.Canonicalize(JsonSerializer.SerializeToElement(authority));
        // raw: the exact live grant set, every revocation and each immutable notification commit together.
        var statements = new List<SurrealQuery>
        {
            SurrealQuery.Of("BEGIN"),
        };
        statements.AddRange(guards);
        statements.Add(SurrealGeneratedStatementScope.Assign(selection, "relinquish_grant_set", "_relinquish_grant_set"));
        statements.Add(SurrealQuery.Of("IF array::len($_relinquish_grant_set) != $_relinquish_grant_count { THROW 'CONSENT_LIFECYCLE_CHANGED' }")
            .WithParam("_relinquish_grant_count", grants.Count));
        ConsentNotificationPlan? destination = null;
        for (var index = 0; index < grants.Count; index++)
        {
            var grant = grants[index];
            var original = Snapshot(grant);
            var notification = destination is null
                ? await ConsentNotificationPlan.PrepareAsync(executor, original, ConsentWebhookEventType.Revoked, now, RelinquishDetail, ct, "consent_relinquish")
                : destination.ForTransition(original, ConsentWebhookEventType.Revoked, now, RelinquishDetail);
            if (destination is null) statements.AddRange(notification.DestinationFence);
            destination ??= notification;
            statements.Add(SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Grant>(SurrealRecordGuid.BareId(grant.Id))
                .Where(row => row.Version == grant.Version && row.RevokedAt == null && row.GrantorUserId == grantor
                    && row.TenantId == tenant && row.Scopes == grant.Scopes && row.Origin == grant.Origin
                    && row.ParticipationRef == grant.ParticipationRef && row.GrantedAt == grant.GrantedAt && row.ExpiresAt == grant.ExpiresAt)
                .Set(row => row.Version, grant.Version + 1).Set(row => row.RevokedAt, now).Build(),
                "consent_relinquish_grant_" + index, "_consent_relinquish_grant"));
            statements.Add(SurrealQuery.Of("IF $_consent_relinquish_grant = NONE OR $_consent_relinquish_grant = [] { THROW 'CONSENT_LIFECYCLE_CHANGED' }"));
            statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(notification.Audit), "consent_relinquish_audit_" + index));
            statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(notification.Event), "consent_relinquish_event_" + index));
            statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(notification.Evidence(original, authorityJson)), "consent_relinquish_proof_" + index));
        }
        if (live is not null) statements.AddRange(SurrealTenantMemberLinkStore.RetireStatements(live, now));
        statements.Add(SurrealQuery.Of("COMMIT"));
        var query = SurrealQuery.Combine(statements.ToArray());
        try
        {
            await SurrealTransientConflict.RetryOnConflictAsync(async () =>
            {
                var response = await executor.ExecuteAsync(query, ct); response.EnsureAllOk(); return response;
            }, ct);
            return AZOAResult<ConsentRelinquishReceipt>.Success(receipt,
                grants.Count == 0 ? "No live grant from this member remained." : "Every live grant from this member was relinquished.");
        }
        catch (SurrealStatementException exception) when (exception.Message.Contains(SigningAuthorityFence.FailureMarker, StringComparison.Ordinal))
        {
            return AZOAResult<ConsentRelinquishReceipt>.FailureWithCode("Current tenant authority changed.", AzoaErrorCodes.Forbidden);
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message)
            || exception.Message.Contains(Conflict, StringComparison.Ordinal))
        {
            return AZOAResult<ConsentRelinquishReceipt>.FailureWithCode(
                "The member's grants changed concurrently; retry the same request.", AzoaErrorCodes.Conflict);
        }
    }

    /// <summary>
    /// A linked person stopped being eligible: in one transaction the link retires, every live UserExplicit grant the person gave this
    /// tenant is revoked with the same revocation audit, event and proof rows relinquish writes, and the retirement is audited once.
    /// </summary>
    public async Task RetireIneligibleLinkAsync(TenantMemberLinkInfo link, CancellationToken ct = default)
    {
        var grantor = SurrealLink.ToLink("user", link.UserId.ToString("N"))!;
        var tenant = SurrealLink.ToLink("user", link.TenantId.ToString("N"))!;
        var selection = SurrealQuery<Grant>.From()
            .Where(row => row.GrantorUserId == grantor && row.TenantId == tenant && row.Origin == RelinquishableOrigin && row.RevokedAt == null)
            .OrderBy(row => row.Id);
        var grants = await executor.QueryAsync<Grant>(selection, ct);
        var now = DateTimeOffset.UtcNow;
        var linkId = link.LinkId.ToString("N");
        var authorityJson = CanonicalJson.Canonicalize(JsonSerializer.SerializeToElement(new { system = "member-link-ineligible", linkId }));
        // raw: the link retirement, every grant revocation and each immutable notification commit together.
        var statements = new List<SurrealQuery>
        {
            SurrealQuery.Of("BEGIN"),
            SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<AZOA.WebAPI.Persistence.SurrealDb.Models.TenantMemberLink>(linkId)
                .Where(row => row.RetiredAt == null && row.ConfirmedAt != null)
                .Set(row => row.RetiredAt, now).Set(row => row.RetireKey, linkId).Build(), "link_ineligible", "_link_ineligible"),
            SurrealGeneratedStatementScope.RequireResult("_link_ineligible", "CONSENT_LIFECYCLE_CHANGED"),
        };
        ConsentNotificationPlan? destination = null;
        for (var index = 0; index < grants.Count; index++)
        {
            var grant = grants[index];
            var original = Snapshot(grant);
            var notification = destination is null
                ? await ConsentNotificationPlan.PrepareAsync(executor, original, ConsentWebhookEventType.Revoked, now, IneligibleDetail, ct, "consent_ineligible")
                : destination.ForTransition(original, ConsentWebhookEventType.Revoked, now, IneligibleDetail);
            if (destination is null) statements.AddRange(notification.DestinationFence);
            destination ??= notification;
            statements.Add(SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<Grant>(SurrealRecordGuid.BareId(grant.Id))
                .Where(row => row.Version == grant.Version && row.RevokedAt == null && row.GrantorUserId == grantor && row.TenantId == tenant)
                .Set(row => row.Version, grant.Version + 1).Set(row => row.RevokedAt, now).Build(),
                "consent_ineligible_grant_" + index, "_consent_ineligible_grant"));
            statements.Add(SurrealQuery.Of("IF $_consent_ineligible_grant = NONE OR $_consent_ineligible_grant = [] { THROW 'CONSENT_LIFECYCLE_CHANGED' }"));
            statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(notification.Audit), "consent_ineligible_audit_" + index));
            statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(notification.Event), "consent_ineligible_event_" + index));
            statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(notification.Evidence(original, authorityJson)), "consent_ineligible_proof_" + index));
        }
        statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(SurrealTenantMemberLinkStore.NewAudit("retired", link.TenantId,
            link.ExternalSubject, link.UserId, "system", link.CreatedByHandoffId, "LINKED_PERSON_INELIGIBLE")), "link_ineligible_audit"));
        statements.Add(SurrealQuery.Of("COMMIT"));
        try
        {
            await SurrealTransientConflict.RetryOnConflictAsync(async () =>
            {
                var response = await executor.ExecuteAsync(SurrealQuery.Combine(statements.ToArray()), ct); response.EnsureAllOk(); return response;
            }, ct);
        }
        catch (SurrealStatementException exception) when (exception.Message.Contains(Conflict, StringComparison.Ordinal)) { /* already retired or grants changed: the next read retries */ }
    }
}
