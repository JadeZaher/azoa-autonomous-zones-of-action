namespace AZOA.WebAPI.Tests.Signing;

/// <summary>
/// Trimmed real response of GET https://testnet-idx.algonode.cloud/v2/transactions?txid=ZQRERI4C4U3XIU65XS2MWSY7FYKQMXRQFA3Q5ZF5CJ3JR3JDVBFA
/// (testnet platform-unit genesis, captured 2026-12-05). Transaction-specific fields are replaced by each fixture's own wire.
/// </summary>
internal static class AlgorandIndexerFixtures
{
    /// <summary>algonode returns a non-empty next-token even for a single-result txid lookup.</summary>
    public const string AlgonodeTxidNextToken = "9Q0rBAAAAAAAAAAA";

    /// <summary>Receipt fields the real indexer adds beyond what observation reads.</summary>
    public static readonly IReadOnlyDictionary<string, object> AlgonodeReceiptExtras = new Dictionary<string, object>
    {
        ["close-rewards"] = 0, ["closing-amount"] = 0, ["genesis-id"] = "testnet-v1.0",
        ["genesis-hash"] = "SGO1GKSzyE7IEPItTxCByw9x8FmnrCDexi9/cOUJOiI=", ["intra-round-offset"] = 0,
        ["receiver-rewards"] = 0, ["round-time"] = 1796500335, ["sender-rewards"] = 0,
        ["signature"] = new Dictionary<string, object> { ["sig"] = "u41kcX6Fg9RCxlSQdzBnvgkJiUs5N54ldhrMgJlwEB+7PCxT1Kj0NZKmyKDapnZANbrfjlTWwXYdhjAA+j+/Aw==" },
    };
}
