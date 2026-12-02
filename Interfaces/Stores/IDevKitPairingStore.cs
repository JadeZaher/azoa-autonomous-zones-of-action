using AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Interfaces.Stores;

/// <summary>The counter row an attempt used and the member count inside the window (ceiling + 1 when refused).</summary>
public sealed record DevKitAttemptMarker(string Id, int CountInWindow);

/// <summary>DevKit login pairings and the code-attempt markers; see <c>Services/DevKit/AGENTS.md</c>.</summary>
public interface IDevKitPairingStore
{
    /// <summary>Creates a pending pairing; false means the code hash collided with a live row (caller mints another code).</summary>
    Task<bool> TryCreateAsync(DevkitPairing row, CancellationToken ct = default);

    /// <summary>Reads a pairing by its public id, or null.</summary>
    Task<DevkitPairing?> GetAsync(string pairingId, CancellationToken ct = default);

    /// <summary>Reads a pairing by the SHA-256 hex of its normalized user code, or null.</summary>
    Task<DevkitPairing?> GetByCodeHashAsync(string codeHash, CancellationToken ct = default);

    /// <summary>Moves a still-pending, unexpired pairing to approved or denied; false means another writer or the clock got there first.</summary>
    Task<bool> TryDecideAsync(string pairingId, string status, string decidedBy, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>Compare-and-set approved to redeemed on an unexpired row; exactly one concurrent caller gets true.</summary>
    Task<bool> TryRedeemAsync(string pairingId, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>Stamps the poll time unless the previous poll is newer than <paramref name="minimumInterval"/>; false means slow down.</summary>
    Task<bool> TryClaimPollAsync(string pairingId, DateTimeOffset now, TimeSpan minimumInterval, CancellationToken ct = default);

    /// <summary>Takes one slot from the member window counter by compare-and-set; at the ceiling it writes nothing and reports ceiling + 1, so retries neither extend a lockout nor grow the table.</summary>
    Task<DevKitAttemptMarker> RecordAttemptAsync(string memberKey, DateTimeOffset now, TimeSpan window, int ceiling, CancellationToken ct = default);

    /// <summary>Gives the slot back once its code turned out to be a real one.</summary>
    Task ClearAttemptAsync(string memberKey, string attemptId, CancellationToken ct = default);

    /// <summary>Deletes up to <paramref name="batchSize"/> pairings past expiry plus <paramref name="grace"/> and as many stale attempt counters; returns the rows removed.</summary>
    Task<int> SweepAsync(DateTimeOffset now, TimeSpan grace, int batchSize, CancellationToken ct = default);
}
