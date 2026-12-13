using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Blockchain;

namespace AZOA.WebAPI.Helpers;

/// <summary>Hashes immutable fungible intent, quote and provider preparation identities.</summary>
public static class FungibleCreationIdentity
{
    public static string OperationId(Guid actor, Guid? tenant, string key)
        => CanonicalJson.Hash(new { Domain = "fungible-create/1", Actor = actor, Tenant = tenant, Key = key });
    public static string IntentHash(FungibleCreationIntent intent) => CanonicalJson.Hash(intent with { Quote = null });
    public static string QuoteId(FungibleCreationQuote quote) => CanonicalJson.Hash(quote with { QuoteId = "" });
    public static string PreparationId(FungibleCreationIntent intent)
        => CanonicalJson.Hash(new { Domain = "fungible-create/1", intent.PreparationKey, intent.Generation, Hash = CanonicalJson.Hash(intent) });
    /// <summary>Replay-window guard key (SHA-256 of the genesis scope); bounded by the chain's window, not exactly-once (see Providers/Blockchain/AGENTS.md §genesis-replay-key).</summary>
    public static string GenesisReplayKeyHex(string chainType, ChainNetwork network, string platformTokenId)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"azoa-genesis|{chainType}|{network}|{platformTokenId}")));
    /// <summary>The 32-byte replay key, or null when the intent carries none or it is not 64 lowercase hex characters.</summary>
    public static byte[]? ReplayKeyBytes(FungibleCreationIntent intent)
        => intent.ReplayKeyHex is { Length: 64 } hex && hex.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f')
            ? Convert.FromHexString(hex) : null;
    public static bool IsValidReplayKey(FungibleCreationIntent intent) => intent.ReplayKeyHex is null || ReplayKeyBytes(intent) is not null;
    public static bool IsValidFeeCap(FungibleCreationIntent intent)
        => intent.MaxNetworkFeeBaseUnits is null || UInt64Text.TryParse(intent.MaxNetworkFeeBaseUnits, out _);
    public static bool ExceedsFeeCap(FungibleCreationIntent intent, ulong fee)
        => intent.MaxNetworkFeeBaseUnits is not null && fee > UInt64Text.Parse(intent.MaxNetworkFeeBaseUnits);
    public static bool IsValidQuote(FungibleCreationIntent intent)
        => intent.Quote is { } quote && quote.QuoteId == QuoteId(quote) && quote.IntentHash == IntentHash(intent)
            && quote.PayerAddress == intent.CreatorAddress;
}
