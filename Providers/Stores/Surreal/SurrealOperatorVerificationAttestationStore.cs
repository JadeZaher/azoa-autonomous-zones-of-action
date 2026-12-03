using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <inheritdoc/>
public sealed class SurrealOperatorVerificationAttestationStore(ISurrealExecutor executor) : IOperatorVerificationAttestationStore
{
    /// <summary>Retry budget for engine write conflicts: above the library default of 8 so a 6-way first-attestation race always resolves.</summary>
    private const int ConflictRetries = 16;

    private const string ConflictMarker = "OPERATOR_ATTESTATION_CONFLICT";
    private const string ConflictGuard = "IF $_attest_state = NONE OR $_attest_state = [] { THROW 'OPERATOR_ATTESTATION_CONFLICT' }";

    /// <summary>Record key for a (kind, subject) pair.</summary>
    public static string RecordKey(string kind, Guid subjectId) => $"{kind}_{subjectId:N}";

    /// <inheritdoc/>
    public Task<OperatorVerificationAttestation?> GetAsync(string kind, Guid subjectId, CancellationToken ct = default)
        => executor.QuerySingleAsync<OperatorVerificationAttestation>(
            SurrealQuery<OperatorVerificationAttestation>.Key(RecordKey(kind, subjectId)), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<OperatorVerificationAttestation>> ListAsync(string? kind, CancellationToken ct = default)
    {
        var query = SurrealQuery<OperatorVerificationAttestation>.From();
        if (kind is not null)
            query = query.Where(row => row.Kind == kind);
        return await executor.QueryAsync<OperatorVerificationAttestation>(query.OrderByDescending(row => row.AttestedAt), ct);
    }

    /// <inheritdoc/>
    public Task<bool> TryAttestAsync(OperatorVerificationAttestation candidate, long? expectedVersion,
        OperatorVerificationAttestationAudit audit, CancellationToken ct = default)
    {
        var state = expectedVersion is { } expected
            ? SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<OperatorVerificationAttestation>(candidate.Id)
                .Where(row => row.Version == expected)
                .Set(row => row.Reason, candidate.Reason)
                .Set(row => row.AttestedBy, candidate.AttestedBy)
                .Set(row => row.AttestedAt, candidate.AttestedAt)
                .Set(row => row.ExpiresAt, candidate.ExpiresAt)
                .Set(row => row.Posture, candidate.Posture)
                .Set(row => row.Version, candidate.Version)
                .Unset(row => row.WithdrawnAt)
                .Unset(row => row.WithdrawnBy)
                .Unset(row => row.WithdrawnReason).Build(), "attest_state", "_attest_state")
            : SurrealGeneratedStatementScope.Assign(SurrealWriter.Create(candidate), "attest_state", "_attest_state");
        return CommitAsync(state, audit, ct);
    }

    /// <inheritdoc/>
    public Task<bool> TryWithdrawAsync(OperatorVerificationAttestation current, string withdrawnBy, string reason,
        DateTimeOffset at, OperatorVerificationAttestationAudit audit, CancellationToken ct = default)
    {
        var expected = current.Version;
        var state = SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<OperatorVerificationAttestation>(current.Id)
            .Where(row => row.Version == expected && row.WithdrawnAt == null)
            .Set(row => row.WithdrawnAt, (DateTimeOffset?)at)
            .Set(row => row.WithdrawnBy, withdrawnBy)
            .Set(row => row.WithdrawnReason, reason)
            .Set(row => row.Version, expected + 1).Build(), "attest_state", "_attest_state");
        return CommitAsync(state, audit, ct);
    }

    private async Task<bool> CommitAsync(SurrealQuery state, OperatorVerificationAttestationAudit audit, CancellationToken ct)
    {
        // raw: BEGIN/COMMIT and the CAS guard make the state change and its audit row one atomic unit.
        var transaction = SurrealQuery.Combine(
            SurrealQuery.Of("BEGIN"),
            state,
            SurrealQuery.Of(ConflictGuard),
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(audit), "attest_audit"),
            SurrealQuery.Of("COMMIT"));
        try
        {
            // SurrealDB aborts every contender at COMMIT on a write conflict; retry so the loser re-reads and reports a lost race.
            await SurrealTransientConflict.RetryOnConflictAsync(async () =>
            {
                (await executor.ExecuteAsync(transaction, ct)).EnsureAllOk();
                return true;
            }, ct, ConflictRetries);
            return true;
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message)
            || exception.Message.Contains(ConflictMarker, StringComparison.Ordinal)
            || exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task AppendAuditAsync(OperatorVerificationAttestationAudit audit, CancellationToken ct = default)
    {
        var response = await executor.ExecuteAsync(SurrealWriter.Create(audit), ct);
        response.EnsureAllOk();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<OperatorVerificationAttestationAudit>> ListAuditAsync(string? kind, Guid? subjectId, int limit, CancellationToken ct = default)
    {
        var query = SurrealQuery<OperatorVerificationAttestationAudit>.From();
        if (kind is not null)
            query = query.Where(row => row.Kind == kind);
        if (subjectId is { } subject)
        {
            var key = subject.ToString("N");
            query = query.Where(row => row.SubjectId == key);
        }
        return await executor.QueryAsync<OperatorVerificationAttestationAudit>(
            query.OrderByDescending(row => row.OccurredAt).Limit(Math.Clamp(limit, 1, 200)), ct);
    }
}
