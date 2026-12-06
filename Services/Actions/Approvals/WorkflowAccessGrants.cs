using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Models.Actions;
using WorkflowAccessGrant = AZOA.WebAPI.Persistence.SurrealDb.Models.WorkflowAccessGrant;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>One effective run grant as the owner sees it; <see cref="Stored"/> is false for a legacy grant with no row yet.</summary>
public sealed record WorkflowRunGrantView(string Subject, string Source, bool Live, bool Stored, DateTimeOffset? GrantedAt, DateTimeOffset? RevokedAt);

/// <summary>
/// Who may run a published workflow besides its owner (spec §B, D1). A stored row decides for its subject; a subject with no row
/// falls back to the legacy run_access / invited_user_ids fields, so nothing that ran before stops. See Services/Actions/Approvals/AGENTS.md §run-grants.
/// </summary>
public sealed class WorkflowAccessGrants(IMemberApprovalStore store, TimeProvider clock)
{
    public const string AnyMember = "any-member";

    public static string MemberSubject(Guid userId) => "member:" + userId.ToString("N");

    /// <summary>Record id of a (workflow, subject) grant; the migration computes the same value in SurrealQL.</summary>
    public static string GrantId(Guid actionId, string subject)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(actionId.ToString("N") + "|" + subject)))[..32];

    /// <summary>Run decision for a non-owner of a published workflow: null when allowed, else the refusal to surface.</summary>
    public async Task<string?> RunRefusalAsync(ActionDefinition action, Guid userId, CancellationToken ct = default)
    {
        var rows = (await store.ListGrantsAsync(action.Id.ToString("N"), ct)).ToDictionary(row => row.Subject);
        if (rows.TryGetValue(MemberSubject(userId), out var mine))
            return mine.RevokedAt is null ? null : "Action not found.";
        if (rows.TryGetValue(AnyMember, out var any))
        {
            if (any.RevokedAt is null) return null;
            return action.InvitedUserIds.Contains(userId) ? null : "Action not found.";
        }
        if (action.RunAccess == ActionRunAccess.InviteOnly && !action.InvitedUserIds.Contains(userId))
            return "This action requires an invitation — request access.";
        return null;
    }

    /// <summary>The effective grants of the owner's workflow, legacy ones included as unstored rows.</summary>
    public async Task<IReadOnlyList<WorkflowRunGrantView>> ListAsync(ActionDefinition action, CancellationToken ct)
    {
        var rows = (await store.ListGrantsAsync(action.Id.ToString("N"), ct)).ToDictionary(row => row.Subject);
        var views = rows.Values.Select(row => new WorkflowRunGrantView(row.Subject, row.Source, row.RevokedAt is null, true, row.GrantedAt, row.RevokedAt)).ToList();
        if (action.IsPublic && action.RunAccess == ActionRunAccess.Open && !rows.ContainsKey(AnyMember))
            views.Add(new WorkflowRunGrantView(AnyMember, "grandfathered", true, false, null, null));
        foreach (var invited in action.InvitedUserIds.Where(id => !rows.ContainsKey(MemberSubject(id))))
            views.Add(new WorkflowRunGrantView(MemberSubject(invited), "invite", true, false, null, null));
        return views.OrderBy(view => view.Subject == AnyMember ? 0 : 1).ThenBy(view => view.Subject, StringComparer.Ordinal).ToList();
    }

    /// <summary>Owner grants (<paramref name="live"/>) or revokes <paramref name="subject"/>. Validation of ownership is the caller's.</summary>
    public async Task<string?> SetAsync(ActionDefinition action, Guid ownerId, string subject, bool live, CancellationToken ct)
    {
        if (subject != AnyMember && !(subject.StartsWith("member:", StringComparison.Ordinal) && Guid.TryParseExact(subject[7..], "N", out var member) && member != ownerId))
            return "A grant names any-member or member:<id> other than the owner.";
        var now = clock.GetUtcNow();
        var id = GrantId(action.Id, subject);
        var existing = (await store.ListGrantsAsync(action.Id.ToString("N"), ct)).FirstOrDefault(row => row.Subject == subject);
        await store.UpsertGrantAsync(new WorkflowAccessGrant
        {
            Id = id,
            ActionId = action.Id.ToString("N"),
            Subject = subject,
            Source = existing?.Source ?? (subject == AnyMember && action.RunAccess == ActionRunAccess.Open && action.IsPublic ? "grandfathered" : "owner"),
            GrantedBy = live ? ownerId.ToString("N") : existing?.GrantedBy ?? ownerId.ToString("N"),
            GrantedAt = live ? now : existing?.GrantedAt ?? now,
            RevokedAt = live ? null : now,
            RevokedBy = live ? null : ownerId.ToString("N"),
        }, ct);
        return null;
    }
}
