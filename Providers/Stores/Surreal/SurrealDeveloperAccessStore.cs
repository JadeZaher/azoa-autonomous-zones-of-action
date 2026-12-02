using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <inheritdoc/>
public sealed class SurrealDeveloperAccessStore(ISurrealExecutor executor) : IDeveloperAccessStore
{
    private const string ConflictMarker = "DEVELOPER_ACCESS_CONFLICT";
    private const string ConflictGuard = "IF $_access_state = NONE OR $_access_state = [] { THROW 'DEVELOPER_ACCESS_CONFLICT' }";

    /// <summary>Record key for a member.</summary>
    public static string RecordKey(Guid userId) => userId.ToString("N");

    /// <inheritdoc/>
    public Task<DeveloperAccessRequest?> GetAsync(Guid userId, CancellationToken ct = default)
        => executor.QuerySingleAsync<DeveloperAccessRequest>(SurrealQuery<DeveloperAccessRequest>.Key(RecordKey(userId)), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DeveloperAccessRequest>> ListAsync(string? status, int limit, CancellationToken ct = default)
    {
        var query = SurrealQuery<DeveloperAccessRequest>.From();
        if (status is not null)
            query = query.Where(row => row.Status == status);
        return await executor.QueryAsync<DeveloperAccessRequest>(
            query.OrderByDescending(row => row.RequestedAt).Limit(Math.Clamp(limit, 1, 200)), ct);
    }

    /// <inheritdoc/>
    public Task<bool> TryOpenAsync(DeveloperAccessRequest candidate, long? expectedVersion, DeveloperAccessAudit audit, CancellationToken ct = default)
    {
        var state = expectedVersion is { } expected
            ? SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<DeveloperAccessRequest>(candidate.Id)
                .Where(row => row.Version == expected && row.Status != "pending")
                .Set(row => row.Purpose, candidate.Purpose)
                .Set(row => row.Status, candidate.Status)
                .Set(row => row.RequestedAt, candidate.RequestedAt)
                .Set(row => row.Version, candidate.Version)
                .Unset(row => row.DecidedAt)
                .Unset(row => row.DecidedBy)
                .Unset(row => row.DecisionReason).Build(), "access_state", "_access_state")
            : SurrealGeneratedStatementScope.Assign(SurrealWriter.Create(candidate), "access_state", "_access_state");
        return CommitAsync(state, audit, ct);
    }

    /// <inheritdoc/>
    public Task<bool> TryDecideAsync(DeveloperAccessRequest current, string status, string decidedBy, string? reason, DateTimeOffset at,
        DeveloperAccessAudit audit, CancellationToken ct = default)
    {
        var expected = current.Version;
        var update = SurrealWriter.UpdateOnly<DeveloperAccessRequest>(current.Id)
            .Where(row => row.Version == expected && row.Status == "pending")
            .Set(row => row.Status, status)
            .Set(row => row.DecidedAt, (DateTimeOffset?)at)
            .Set(row => row.DecidedBy, decidedBy)
            .Set(row => row.Version, expected + 1);
        var state = SurrealGeneratedStatementScope.Assign(
            (reason is null ? update.Unset(row => row.DecisionReason) : update.Set(row => row.DecisionReason, reason)).Build(),
            "access_state", "_access_state");
        return CommitAsync(state, audit, ct);
    }

    private async Task<bool> CommitAsync(SurrealQuery state, DeveloperAccessAudit audit, CancellationToken ct)
    {
        // raw: BEGIN/COMMIT and the CAS guard make the state change and its audit row one atomic unit.
        var transaction = SurrealQuery.Combine(
            SurrealQuery.Of("BEGIN"),
            state,
            SurrealQuery.Of(ConflictGuard),
            SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(audit), "access_audit"),
            SurrealQuery.Of("COMMIT"));
        try
        {
            var response = await executor.ExecuteAsync(transaction, ct);
            response.EnsureAllOk();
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
    public async Task AppendAuditAsync(DeveloperAccessAudit audit, CancellationToken ct = default)
    {
        var response = await executor.ExecuteAsync(SurrealWriter.Create(audit), ct);
        response.EnsureAllOk();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<DeveloperAccessAudit>> ListAuditAsync(Guid? userId, int limit, CancellationToken ct = default)
    {
        var query = SurrealQuery<DeveloperAccessAudit>.From();
        if (userId is { } member)
        {
            var key = member.ToString("N");
            query = query.Where(row => row.UserId == key);
        }
        return await executor.QueryAsync<DeveloperAccessAudit>(
            query.OrderByDescending(row => row.OccurredAt).Limit(Math.Clamp(limit, 1, 200)), ct);
    }
}
