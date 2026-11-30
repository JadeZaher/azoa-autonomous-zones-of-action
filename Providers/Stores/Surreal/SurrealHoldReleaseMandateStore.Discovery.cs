using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

public sealed partial class SurrealHoldReleaseMandateStore
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<HoldReleaseMandate>> ListOwnerAsync(Guid actor, Guid? tenant, int offset, int limit,
        CancellationToken ct = default, string? holdRecordId = null)
    {
        if (actor == Guid.Empty || tenant == Guid.Empty || offset < 0 || limit is < 1 or > 100) return [];
        var actorId = actor.ToString("N"); var tenantId = tenant?.ToString("N");
        var query = SurrealQuery<HoldReleaseMandate>.From().Where(row => row.ActorUserId == actorId && row.TenantId == tenantId);
        // owner scope above is always applied, so a hold filter can only narrow what the caller already owns
        if (holdRecordId is not null) query = query.Where(row => row.HoldRecordId == holdRecordId);
        return await executor.QueryAsync<HoldReleaseMandate>(
            query.OrderByDescending(row => row.CreatedAt).ThenBy(row => row.Id).Start(offset).Limit(limit), ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<HoldReleaseMandate>> ListExpiredAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
        => await executor.QueryAsync<HoldReleaseMandate>(SurrealQuery<HoldReleaseMandate>.From()
            .Where(row => row.Status == "Active" && row.ExpiresAt <= now && row.OperationId == null
                && row.WorkflowSourceJson == null && row.ExchangeSourceJson == null)
            .OrderBy(row => row.ExpiresAt).ThenBy(row => row.Id).Limit(Math.Clamp(limit, 1, 100)), ct);

    /// <inheritdoc/>
    public async Task<bool> ExpireAsync(HoldReleaseMandate row, DateTimeOffset now, CancellationToken ct = default)
    {
        if (row.Status != "Active" || row.OperationId is not null || row.ExpiresAt > now || row.Version is < 0 or long.MaxValue
            || row.WorkflowSourceJson is not null || row.ExchangeSourceJson is not null) return false;
        // raw: the mandate's terminal transition and the hold's pointer release commit together; a claimed transfer is never expired.
        var statements = new List<SurrealQuery> { SurrealQuery.Of("BEGIN") };
        statements.Add(SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<HoldReleaseMandate>(row.Id)
            .Where(value => value.Version == row.Version && value.Status == "Active" && value.OperationId == null
                && value.WorkflowSourceJson == null && value.ExchangeSourceJson == null)
            .Set(value => value.Version, row.Version + 1).Set(value => value.Status, "Expired")
            .Set(value => value.Detail, "The mandate expiry passed before it executed; no transfer was started.")
            .Set(value => value.UpdatedAt, now).Build(), "mandate_expire", "_mandate_expire"));
        // raw: the database clock decides expiry (as in the release fence), so a fast app clock cannot expire a mandate early.
        statements.Add(SurrealQuery.Of("IF $_mandate_expire = NONE OR $_mandate_expire = [] OR $_mandate_expire.expires_at > time::now() { THROW 'HOLD_MANDATE_CHANGED' }"));
        statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.UpdateOnly<HoldLedger>(row.HoldRecordId)
            .Where(value => value.ActiveReleaseMandateId == row.Id && value.ActiveCommandId == null)
            .Unset(value => value.ActiveReleaseMandateId).Build(), "mandate_expire_pointer"));
        statements.Add(SurrealQuery.Of("COMMIT"));
        var query = SurrealQuery.Combine(statements.ToArray());
        try
        {
            await SurrealTransientConflict.RetryOnConflictAsync(async () =>
            {
                var result = await executor.ExecuteAsync(query, ct); result.EnsureAllOk(); return result;
            }, ct);
            return true;
        }
        catch (SurrealStatementException exception) when (exception.Message.Contains("HOLD_MANDATE_CHANGED", StringComparison.Ordinal))
        {
            return (await GetAsync(row.Id, ct))?.Status == "Expired";
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<HoldReleaseMandate>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default)
        => await executor.QueryAsync<HoldReleaseMandate>(SurrealQuery<HoldReleaseMandate>.From()
            .Where(row => row.Status == "Active" && row.NotBefore <= now && row.ExpiresAt > now)
            .Where(row => row.NextAttemptAt == null || row.NextAttemptAt <= now)
            .OrderBy(row => row.NextAttemptAt!).ThenBy(row => row.Id).Limit(Math.Clamp(limit, 1, 100)), ct);

    /// <inheritdoc/>
    public async Task<bool> ScheduleAsync(HoldReleaseMandate expected, DateTimeOffset next, CancellationToken ct = default)
    {
        var query = SurrealWriter.UpdateOnly<HoldReleaseMandate>(expected.Id)
            .Where(row => row.Version == expected.Version && row.Status == "Active" && row.NextAttemptAt == expected.NextAttemptAt
                && row.OperationId == expected.OperationId)
            .Set(row => row.NextAttemptAt, (DateTimeOffset?)next).Build();
        var result = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var response = await executor.ExecuteAsync(query, ct); response.EnsureAllOk(); return response;
        }, ct);
        return result.GetValues<HoldReleaseMandate>(0).Any();
    }
}
