using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <inheritdoc/>
public sealed class SurrealDevKitPairingStore(ISurrealExecutor executor) : IDevKitPairingStore
{
    /// <inheritdoc/>
    public async Task<bool> TryCreateAsync(DevkitPairing row, CancellationToken ct = default)
    {
        try
        {
            (await executor.ExecuteAsync(SurrealWriter.Create(row), ct)).EnsureAllOk();
            return true;
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message)
            || exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public Task<DevkitPairing?> GetAsync(string pairingId, CancellationToken ct = default)
        => executor.QuerySingleAsync<DevkitPairing>(SurrealQuery<DevkitPairing>.Key(pairingId), ct);

    /// <inheritdoc/>
    public Task<DevkitPairing?> GetByCodeHashAsync(string codeHash, CancellationToken ct = default)
        => executor.QuerySingleAsync<DevkitPairing>(
            SurrealQuery<DevkitPairing>.From().Where(row => row.UserCodeHash == codeHash).Limit(1), ct);

    /// <inheritdoc/>
    public async Task<bool> TryDecideAsync(string pairingId, string status, string decidedBy, DateTimeOffset now, CancellationToken ct = default)
    {
        return await WonAsync(SurrealWriter.UpdateOnly<DevkitPairing>(pairingId)
            .Where(row => row.Status == "pending" && row.ExpiresAt > now)
            .Set(row => row.Status, status)
            .Set(row => row.DecidedBy, decidedBy)
            .Set(row => row.DecidedAt, (DateTimeOffset?)now).Build(), ct);
    }

    /// <inheritdoc/>
    public async Task<bool> TryRedeemAsync(string pairingId, DateTimeOffset now, CancellationToken ct = default)
    {
        // Compare-and-set: WHERE and SET are one statement, so of N concurrent redeems exactly one still sees "approved".
        return await WonAsync(SurrealWriter.UpdateOnly<DevkitPairing>(pairingId)
            .Where(row => row.Status == "approved" && row.ExpiresAt > now)
            .Set(row => row.Status, "redeemed")
            .Set(row => row.RedeemedAt, (DateTimeOffset?)now).Build(), ct);
    }

    /// <inheritdoc/>
    public async Task<bool> TryClaimPollAsync(string pairingId, DateTimeOffset now, TimeSpan minimumInterval, CancellationToken ct = default)
    {
        var threshold = now - minimumInterval;
        return await WonAsync(SurrealWriter.UpdateOnly<DevkitPairing>(pairingId)
            .Where(row => row.LastPolledAt == null || row.LastPolledAt <= threshold)
            .Set(row => row.LastPolledAt, (DateTimeOffset?)now).Build(), ct);
    }

    /// <summary>True when the guarded UPDATE matched one row; a storage write conflict between racing callers counts as losing the race.</summary>
    private async Task<bool> WonAsync(SurrealQuery update, CancellationToken ct)
    {
        try
        {
            var response = await executor.ExecuteAsync(update, ct);
            response.EnsureAllOk();
            return response[0].AffectedCount() == 1;
        }
        catch (SurrealStatementException exception) when (exception.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase)
            || exception.Message.Contains("can be retried", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<DevKitAttemptMarker> RecordAttemptAsync(string memberKey, DateTimeOffset now, TimeSpan window, int ceiling, CancellationToken ct = default)
    {
        var marker = new DevkitCodeAttempt { Id = Guid.NewGuid().ToString("N"), MemberKey = memberKey, AttemptedAt = now };
        (await executor.ExecuteAsync(SurrealWriter.Create(marker), ct)).EnsureAllOk();
        var since = now - window;
        var inWindow = await executor.QueryAsync<DevkitCodeAttempt>(SurrealQuery<DevkitCodeAttempt>.From()
            .Where(row => row.MemberKey == memberKey && row.AttemptedAt > since).Limit(ceiling + 1), ct);
        return new DevKitAttemptMarker(marker.Id, inWindow.Count);
    }

    /// <inheritdoc/>
    public async Task ClearAttemptAsync(string memberKey, string attemptId, CancellationToken ct = default)
        => (await executor.ExecuteAsync(SurrealWriter.DeleteOnly<DevkitCodeAttempt>(attemptId).Where(row => row.MemberKey == memberKey).Build(), ct)).EnsureAllOk();
}
