using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.NodeAdmin;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Managers;

public sealed partial class NodeAdminManager
{
    /// <summary>Roles a platform invitation may grant: any seeded built-in role except node-owner (read from the live registry).</summary>
    public async Task<NodeAdminRole?> InvitableRoleAsync(string? roleId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(roleId) || roleId == NodeAdminPermissions.NodeOwnerRoleId) return null;
        var roles = await resolver.SnapshotAsync(store, ct);
        return roles.Roles.TryGetValue(roleId, out var role) && role.BuiltIn ? role : null;
    }

    /// <summary>True when any admin (active or revoked) already holds a credential for the fingerprint.</summary>
    public async Task<bool> IsPublicKeyRegisteredAsync(string fingerprint, CancellationToken ct)
        => await store.GetCredentialAsync(fingerprint, ct) is not null;

    /// <summary>
    /// Creates a pending admin for an accepted invitation: admin row, enrollment and the invitation CAS commit together
    /// (<paramref name="consumeInvitation"/> must match a row or the whole commit rolls back). Returns the enrollment token,
    /// which the caller immediately spends through the normal <c>enroll/start</c> path.
    /// </summary>
    public async Task<AZOAResult<string>> CreateInvitedAdminAsync(string createdBy, string adminRecordId, string username, string displayName,
        string roleId, SurrealQuery consumeInvitation, CancellationToken ct)
    {
        if (!UsernamePattern().IsMatch(username) || displayName.Length is < 1 or > 128)
            return Fail<string>(NodeAdminErrorCodes.ValidationFailed, "The invited admin's username or display name is invalid.");
        var now = clock.GetUtcNow();
        var admin = new NodeAdminAccount
        {
            Id = adminRecordId,
            Username = username,
            DisplayName = displayName,
            Status = NodeAdminAccount.StatusPendingEnrollment,
            RoleIds = [roleId],
            AdminRevision = 1,
            CreatedBy = createdBy,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var (token, enrollment) = NewEnrollment(admin.Id, createdBy, now);
        return await store.CommitAsync(null, [consumeInvitation, SurrealWriter.Create(admin), SurrealWriter.Create(enrollment)], ct) switch
        {
            NodeAdminCommit.Committed => AZOAResult<string>.Success(token),
            NodeAdminCommit.Duplicate => Fail<string>(NodeAdminErrorCodes.UsernameTaken, "That username is already taken."),
            _ => Fail<string>(NodeAdminErrorCodes.Conflict, "The invitation is no longer pending."),
        };
    }
}
