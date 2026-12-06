using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using WorkflowAccessGrant = AZOA.WebAPI.Persistence.SurrealDb.Models.WorkflowAccessGrant;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>One run grant as the owner sees it (a stored row; provenance in <see cref="Source"/>).</summary>
public sealed record WorkflowRunGrantView(string Subject, string Source, bool Live, DateTimeOffset GrantedAt, DateTimeOffset? RevokedAt);

/// <summary>
/// Who may run a published workflow besides its owner (spec §B, D1). The run-access fields (<c>run_access</c>,
/// <c>invited_user_ids</c>) are the one authority; grant rows are their visible, provenance-carrying projection, re-synced by every
/// write path, and can only NARROW (fail closed on disagreement). See Services/Actions/Approvals/AGENTS.md §run-grants.
/// </summary>
public sealed class WorkflowAccessGrants(IMemberApprovalStore store, IActionStore actions, TimeProvider clock, ILogger<WorkflowAccessGrants> logger)
{
    public const string AnyMember = "any-member";

    public static string MemberSubject(Guid userId) => "member:" + userId.ToString("N");

    /// <summary>Record id of a (workflow, subject) grant; the migration computes the same value in SurrealQL.</summary>
    public static string GrantId(Guid actionId, string subject)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(actionId.ToString("N") + "|" + subject)))[..32];

    /// <summary>True when the run-access fields let <paramref name="userId"/> (not the owner) run a published workflow.</summary>
    public static bool FieldsAllow(ActionDefinition action, Guid userId)
        => action.RunAccess == ActionRunAccess.Open || action.InvitedUserIds.Contains(userId);

    /// <summary>Run decision for a non-owner of a published workflow: null when allowed, else the refusal to surface.</summary>
    public async Task<string?> RunRefusalAsync(ActionDefinition action, Guid userId, CancellationToken ct = default)
    {
        var rows = (await store.ListGrantsAsync(action.Id.ToString("N"), ct)).ToDictionary(row => row.Subject);
        var claimed = rows.TryGetValue(MemberSubject(userId), out var mine) && mine.RevokedAt is null
            || rows.TryGetValue(AnyMember, out var any) && any.RevokedAt is null;
        if (!FieldsAllow(action, userId))
        {
            if (claimed) logger.LogWarning("Run grant inconsistency on workflow {ActionId}: a live grant row exceeds run access; refused.", action.Id);
            return action.RunAccess == ActionRunAccess.InviteOnly ? "This action requires an invitation — request access." : "Action not found.";
        }
        // A revoked member row narrows even when the fields would allow (an owner's explicit withdrawal).
        return mine is { RevokedAt: not null, Source: "owner" } ? "Action not found." : null;
    }

    public async Task<IReadOnlyList<WorkflowRunGrantView>> ListAsync(ActionDefinition action, CancellationToken ct)
    {
        await SyncAsync(action, action.UserId, ct);
        return (await store.ListGrantsAsync(action.Id.ToString("N"), ct))
            .Select(row => new WorkflowRunGrantView(row.Subject, row.Source, row.RevokedAt is null, row.GrantedAt, row.RevokedAt))
            .OrderBy(view => view.Subject == AnyMember ? 0 : 1).ThenBy(view => view.Subject, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Owner grants or revokes through the fields (the authority), then re-syncs the rows: any-member ⇔ Open/InviteOnly,
    /// member ⇔ in/out of the invite list. A revoked member also gets a revoked row so a later Open does not readmit them silently.
    /// </summary>
    public async Task<string?> SetAsync(ActionDefinition action, Guid ownerId, string subject, bool live, CancellationToken ct)
    {
        if (subject == AnyMember) action.RunAccess = live ? ActionRunAccess.Open : ActionRunAccess.InviteOnly;
        else if (subject.StartsWith("member:", StringComparison.Ordinal) && Guid.TryParseExact(subject[7..], "N", out var member) && member != ownerId)
        {
            action.InvitedUserIds.Remove(member);
            if (live) action.InvitedUserIds.Add(member);
        }
        else return "A grant names any-member or member:<id> other than the owner.";
        var saved = await actions.UpsertActionAsync(action);
        if (saved.IsError) return saved.Message ?? "The workflow could not be saved.";
        await SyncAsync(action, ownerId, ct, explicitSubject: subject, explicitLive: live);
        return null;
    }

    /// <summary>
    /// Projects the fields onto the rows. Called by every run-access write path (owner grants API, SetRunAccess, invite, revoke
    /// invite, access-request approval) and before listing. Live rows the fields no longer support are revoked; rows the fields
    /// support are (re)opened, except a member the owner explicitly revoked.
    /// </summary>
    public async Task SyncAsync(ActionDefinition action, Guid actorId, CancellationToken ct = default, string? explicitSubject = null, bool explicitLive = false)
    {
        var now = clock.GetUtcNow();
        var rows = (await store.ListGrantsAsync(action.Id.ToString("N"), ct)).ToDictionary(row => row.Subject);
        var wanted = new Dictionary<string, string>();
        if (action.IsPublic && action.Status == ActionStatus.Active && action.RunAccess == ActionRunAccess.Open) wanted[AnyMember] = "grandfathered";
        // Member rows only while published: an unpublished workflow is refused before the invite check, so a live row must not exist.
        if (action.IsPublic && action.Status == ActionStatus.Active && action.RunAccess == ActionRunAccess.InviteOnly)
            foreach (var invited in action.InvitedUserIds.Where(id => id != action.UserId)) wanted[MemberSubject(invited)] = "invite";
        foreach (var (subject, source) in wanted)
        {
            var existing = rows.GetValueOrDefault(subject);
            var reopen = existing is null || existing.RevokedAt is not null && (subject == explicitSubject && explicitLive || subject == AnyMember || existing.Source != "owner");
            if (existing is { RevokedAt: null } || !reopen) continue;
            await store.UpsertGrantAsync(Row(action.Id, subject, subject == explicitSubject ? "owner" : existing?.Source ?? source, actorId, now, null, null), ct);
        }
        foreach (var row in rows.Values.Where(row => row.RevokedAt is null && !wanted.ContainsKey(row.Subject)))
            await store.UpsertGrantAsync(Row(action.Id, row.Subject, row.Subject == explicitSubject ? "owner" : row.Source, Guid.ParseExact(row.GrantedBy, "N"), row.GrantedAt, now, actorId), ct);
        // Invariant: an owner's explicit revocation of a member ALWAYS persists as a revoked "owner" row, whatever the run access or
        // publish state and whether a row existed; projection above never reopens such a row (only an explicit owner re-grant does).
        if (explicitSubject is not null && !explicitLive && explicitSubject != AnyMember
            && rows.GetValueOrDefault(explicitSubject) is not { RevokedAt: not null, Source: "owner" })
            await store.UpsertGrantAsync(Row(action.Id, explicitSubject, "owner", actorId, now, now, actorId), ct);
    }

    private static WorkflowAccessGrant Row(Guid actionId, string subject, string source, Guid grantedBy, DateTimeOffset grantedAt, DateTimeOffset? revokedAt, Guid? revokedBy) => new()
    {
        Id = GrantId(actionId, subject), ActionId = actionId.ToString("N"), Subject = subject, Source = source,
        GrantedBy = grantedBy.ToString("N"), GrantedAt = grantedAt, RevokedAt = revokedAt, RevokedBy = revokedBy?.ToString("N"),
    };
}
