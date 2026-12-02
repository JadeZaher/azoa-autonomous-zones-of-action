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

    private const int CasRetries = 8;

    /// <inheritdoc/>
    public async Task<DevKitAttemptMarker> RecordAttemptAsync(string memberKey, DateTimeOffset now, TimeSpan window, int ceiling, CancellationToken ct = default)
    {
        var seconds = Math.Max(1L, (long)window.TotalSeconds);
        var number = now.ToUnixTimeSeconds() / seconds;
        var id = $"{memberKey}_{number}";
        for (var attempt = 0; attempt < CasRetries; attempt++)
        {
            var counter = await executor.QuerySingleAsync<DevkitCodeAttempt>(SurrealQuery<DevkitCodeAttempt>.Key(id), ct);
            if (counter is null)
            {
                var first = new DevkitCodeAttempt { Id = id, MemberKey = memberKey, WindowStart = DateTimeOffset.FromUnixTimeSeconds(number * seconds), Attempts = 1 };
                if (await TryCreateCounterAsync(first, ct))
                    return new DevKitAttemptMarker(id, 1);
                continue;
            }
            // Over the ceiling: refuse without writing.
            if (counter.Attempts >= ceiling)
                return new DevKitAttemptMarker(id, ceiling + 1);
            var observed = counter.Attempts;
            // Optimistic compare-and-set increment: of parallel callers holding the same observed count, exactly one wins the slot.
            if (await WonAsync(SurrealWriter.UpdateOnly<DevkitCodeAttempt>(id)
                    .Where(row => row.Attempts == observed).Set(row => row.Attempts, observed + 1).Build(), ct))
                return new DevKitAttemptMarker(id, (int)observed + 1);
        }
        // Sustained contention: fail closed.
        return new DevKitAttemptMarker(id, ceiling + 1);
    }

    private async Task<bool> TryCreateCounterAsync(DevkitCodeAttempt counter, CancellationToken ct)
    {
        try
        {
            (await executor.ExecuteAsync(SurrealWriter.Create(counter), ct)).EnsureAllOk();
            return true;
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message)
            || exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task ClearAttemptAsync(string memberKey, string attemptId, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < CasRetries; attempt++)
        {
            var counter = await executor.QuerySingleAsync<DevkitCodeAttempt>(SurrealQuery<DevkitCodeAttempt>.Key(attemptId), ct);
            if (counter is null || counter.MemberKey != memberKey || counter.Attempts <= 0)
                return;
            var observed = counter.Attempts;
            if (await WonAsync(SurrealWriter.UpdateOnly<DevkitCodeAttempt>(attemptId)
                    .Where(row => row.Attempts == observed).Set(row => row.Attempts, observed - 1).Build(), ct))
                return;
        }
    }

    /// <inheritdoc/>
    public async Task<int> SweepAsync(DateTimeOffset now, TimeSpan grace, int batchSize, CancellationToken ct = default)
    {
        var cutoff = now - grace;
        var limit = Math.Clamp(batchSize, 1, 1000);
        var removed = 0;
        foreach (var pairing in await executor.QueryAsync<DevkitPairing>(
                     SurrealQuery<DevkitPairing>.From().Where(row => row.ExpiresAt < cutoff).Limit(limit), ct))
            removed += await WonAsync(SurrealWriter.DeleteOnly<DevkitPairing>(pairing.Id).Where(row => row.ExpiresAt < cutoff).Build(), ct) ? 1 : 0;
        foreach (var counter in await executor.QueryAsync<DevkitCodeAttempt>(
                     SurrealQuery<DevkitCodeAttempt>.From().Where(row => row.WindowStart < cutoff).Limit(limit), ct))
            removed += await WonAsync(SurrealWriter.DeleteOnly<DevkitCodeAttempt>(counter.Id).Where(row => row.WindowStart < cutoff).Build(), ct) ? 1 : 0;
        return removed;
    }
}
