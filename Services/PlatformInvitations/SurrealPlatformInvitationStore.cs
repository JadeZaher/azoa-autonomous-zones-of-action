using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Stores.Surreal;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.PlatformInvitations;

/// <summary>Outcome of an invitation-consuming account transaction.</summary>
public enum InvitationCommit
{
    Committed,
    /// <summary>The invitation was no longer pending and live (spent, revoked or expired concurrently).</summary>
    Spent,
    /// <summary>A record id or UNIQUE index collided (email, username, wallet).</summary>
    Duplicate,
}

/// <summary>Typed SurrealDB access for platform invitations and invite attestations; see <c>Services/PlatformInvitations/AGENTS.md</c> §storage.</summary>
public sealed class SurrealPlatformInvitationStore(ISurrealExecutor executor)
{
    private const string SpentMarker = "PLATFORM_INVITATION_SPENT";

    public async Task CreateAsync(PlatformInvitation invitation, CancellationToken ct)
        => (await executor.ExecuteAsync(SurrealWriter.Create(invitation), ct)).EnsureAllOk();

    public Task<PlatformInvitation?> GetAsync(string id, CancellationToken ct)
        => executor.QuerySingleAsync<PlatformInvitation>(SurrealQuery<PlatformInvitation>.Key(id), ct);

    public Task<PlatformInvitation?> GetByTokenHashAsync(string tokenHash, CancellationToken ct)
        => executor.QuerySingleAsync<PlatformInvitation>(
            SurrealQuery<PlatformInvitation>.From().Where(row => row.TokenHash == tokenHash).Limit(1), ct);

    public async Task<IReadOnlyList<PlatformInvitation>> ListAsync(CancellationToken ct)
        => (await executor.QueryAsync<PlatformInvitation>(SurrealQuery<PlatformInvitation>.From(), ct))
            .OrderByDescending(row => row.CreatedAt).ToArray();

    /// <summary>pending|accepted → revoked; true when this call (or an earlier one) left the row revoked.</summary>
    public async Task<PlatformInvitation?> TryRevokeAsync(string id, string revokedBy, DateTimeOffset now, CancellationToken ct)
    {
        var response = await executor.ExecuteAsync(SurrealWriter.UpdateOnly<PlatformInvitation>(id)
            .Where(row => row.Status != PlatformInvitation.StatusRevoked)
            .Set(row => row.Status, PlatformInvitation.StatusRevoked)
            .Set(row => row.RevokedAt, now)
            .Set(row => row.RevokedBy, revokedBy).Build(), ct);
        response.EnsureAllOk();
        return response.GetValues<PlatformInvitation>(0).FirstOrDefault();
    }

    /// <summary>The pending → accepted CAS; usable inside any surrounding transaction.</summary>
    public static SurrealQuery ConsumeStatement(PlatformInvitation invitation, string acceptedBy, DateTimeOffset now)
        => SurrealWriter.UpdateOnly<PlatformInvitation>(invitation.Id)
            .Where(row => row.Status == PlatformInvitation.StatusPending && row.TokenHash == invitation.TokenHash && row.ExpiresAt > now)
            .Set(row => row.Status, PlatformInvitation.StatusAccepted)
            .Set(row => row.AcceptedAt, now)
            .Set(row => row.AcceptedByUserId, acceptedBy).Build();

    /// <summary>Consumes the invitation, creates the user and (optionally) its invite attestation in one transaction.</summary>
    public async Task<InvitationCommit> CreateAccountAsync(PlatformInvitation invitation, IUser user, PlatformInviteAttestation? attestation,
        DateTimeOffset now, CancellationToken ct)
    {
        // raw: BEGIN/COMMIT only; invitation spend, account creation and its attestation must commit or roll back together.
        var statements = new List<SurrealQuery>
        {
            SurrealQuery.Of("BEGIN"),
            SurrealGeneratedStatementScope.Assign(ConsumeStatement(invitation, user.Id.ToString("N"), now), "invite_consume", "_invite_consume"),
            SurrealQuery.Of("IF $_invite_consume = NONE OR $_invite_consume = [] { THROW 'PLATFORM_INVITATION_SPENT' }"),
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(SurrealUserStore.ToPoco(user)), "invite_user"),
        };
        if (attestation is not null)
            statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(attestation), "invite_attestation"));
        statements.Add(SurrealQuery.Of("COMMIT"));
        return await CommitAsync(SurrealQuery.Combine(statements.ToArray()), ct);
    }

    public Task<PlatformInviteAttestation?> GetAttestationAsync(Guid userId, CancellationToken ct)
        => executor.QuerySingleAsync<PlatformInviteAttestation>(SurrealQuery<PlatformInviteAttestation>.Key(userId.ToString("N")), ct);

    /// <summary>Live → revoked; null when there was no live attestation.</summary>
    public async Task<PlatformInviteAttestation?> TryRevokeAttestationAsync(Guid userId, string revokedBy, DateTimeOffset now, CancellationToken ct)
    {
        var response = await executor.ExecuteAsync(SurrealWriter.UpdateOnly<PlatformInviteAttestation>(userId.ToString("N"))
            .Where(row => row.RevokedAt == null)
            .Set(row => row.RevokedAt, now)
            .Set(row => row.RevokedBy, revokedBy).Build(), ct);
        response.EnsureAllOk();
        return response.GetValues<PlatformInviteAttestation>(0).FirstOrDefault();
    }

    /// <summary>AwaitingEmailProof true → false; true only for the call that flipped it.</summary>
    public async Task<bool> TryCompleteEmailProofAsync(Guid userId, CancellationToken ct)
    {
        var response = await executor.ExecuteAsync(SurrealWriter.UpdateOnly<PlatformInviteAttestation>(userId.ToString("N"))
            .Where(row => row.AwaitingEmailProof == true && row.RevokedAt == null)
            .Set(row => row.AwaitingEmailProof, false).Build(), ct);
        response.EnsureAllOk();
        return response.GetValues<PlatformInviteAttestation>(0).Any();
    }

    private async Task<InvitationCommit> CommitAsync(SurrealQuery batch, CancellationToken ct)
    {
        try
        {
            await SurrealTransientConflict.RetryOnConflictAsync(async () =>
            {
                var response = await executor.ExecuteAsync(batch, ct);
                response.EnsureAllOk();
                return true;
            }, ct);
            return InvitationCommit.Committed;
        }
        catch (SurrealStatementException exception) when (exception.Message.Contains(SpentMarker, StringComparison.Ordinal))
        {
            return InvitationCommit.Spent;
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message)
            || exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return InvitationCommit.Duplicate;
        }
    }
}
