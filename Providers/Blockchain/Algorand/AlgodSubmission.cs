using System.Net;

namespace AZOA.WebAPI.Providers.Blockchain.Algorand;

/// <summary>Classifies algod broadcast rejections; see <c>Providers/Blockchain/AGENTS.md</c> §indexer-txid.</summary>
internal static class AlgodSubmission
{
    /// <summary>True when algod refused because another transaction from this sender still holds the same lease.</summary>
    public static async Task<bool> IsLeaseInUseAsync(HttpResponseMessage response, CancellationToken ct)
        => response.StatusCode == HttpStatusCode.BadRequest
            && (await response.Content.ReadAsStringAsync(ct)).Contains("overlapping lease", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when algod rejected a re-broadcast because the exact transaction is already confirmed
    /// ("transaction already in ledger"). That is "already submitted — go observe", never a retryable failure.
    /// </summary>
    public static async Task<bool> IsAlreadyInLedgerAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.BadRequest) return false;
        var body = await response.Content.ReadAsStringAsync(ct);
        return body.Contains("already in ledger", StringComparison.OrdinalIgnoreCase);
    }
}
