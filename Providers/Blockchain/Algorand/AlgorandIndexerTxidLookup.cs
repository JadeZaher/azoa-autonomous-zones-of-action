using System.Text.Json;

namespace AZOA.WebAPI.Providers.Blockchain.Algorand;

/// <summary>Completeness rule for indexer <c>/v2/transactions?txid=</c> lookups; see <c>Providers/Blockchain/AGENTS.md</c> §indexer-txid.</summary>
internal static class AlgorandIndexerTxidLookup
{
    /// <summary>
    /// True when a txid page cannot be trusted as complete. A txid is unique, so a page that returned a
    /// transaction is decided by that transaction; real indexers (algonode) attach a non-empty next-token
    /// even then. Only an EMPTY page with a continuation stays inconclusive.
    /// </summary>
    public static bool IsInconclusive(JsonElement root, int returnedCount)
        => returnedCount == 0 && HasContinuation(root);

    /// <summary>True when the page carries a non-null, non-empty next-token (or a malformed one).</summary>
    public static bool HasContinuation(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("next-token", out var token) && token.ValueKind != JsonValueKind.Null
            && (token.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(token.GetString()));
}
