using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AlgorandEncoder = Algorand.Utils.Encoder;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Providers.Blockchain.Algorand;

public partial class AlgorandProvider
{
    private const double ApproximateSecondsPerRound = 2.8;

    /// <inheritdoc/>
    public async Task<AZOAResult<FungibleCreationPreview>> SimulateFungibleCreationAsync(FungibleCreationIntent intent, CancellationToken ct = default)
    {
        if (!ValidFungibleIntent(intent) || (intent.SigningContext.IsPlatform && intent.CreatorAddress != ResolvePlatformAddress()))
            return AZOAResult<FungibleCreationPreview>.Failure("Valid creation intent is required.");
        AlgodSuggestedParams parameters;
        try { parameters = await ValidatedTransactionParametersAsync(ct); }
        catch (HttpRequestException ex) { return AZOAResult<FungibleCreationPreview>.Failure("Algod transaction parameters are unavailable: " + ex.Message); }
        var tx = BuildFungibleTransaction(intent, parameters);
        tx.Fee = AvmFee(tx, parameters);
        tx.Fee = AvmFee(tx, parameters); // The fee is part of the encoded size it is priced on: the second pass settles it.
        if (FungibleCreationIdentity.ExceedsFeeCap(intent, tx.Fee!.Value))
            return AZOAResult<FungibleCreationPreview>.Failure("Network fee exceeds the creation fee cap.");
        var failure = await SimulationFailureAsync(AlgorandEncoder.EncodeToMsgPackOrdered(tx), ct);
        var rounds = tx.LastValid!.Value - tx.FirstValid!.Value;
        return AZOAResult<FungibleCreationPreview>.Success(new FungibleCreationPreview(failure is null, failure,
            tx.Fee.Value.ToString(CultureInfo.InvariantCulture), FungibleCreationReservedBalance, NativeCurrencyCode, NativeCurrencyDecimals,
            tx.FirstValid.Value.ToString(CultureInfo.InvariantCulture), tx.LastValid.Value.ToString(CultureInfo.InvariantCulture),
            DateTimeOffset.UtcNow.AddSeconds(rounds * ApproximateSecondsPerRound),
            new FungibleCreationAssetFields(intent.Name, intent.UnitName, intent.TotalBaseUnits, intent.Decimals, intent.DefaultFrozen,
                intent.ManagerAddress, intent.ReserveAddress, intent.FreezeAddress, intent.ClawbackAddress, intent.ReplayKeyHex)));
    }

    /// <summary>Posts the unsigned transaction to algod simulate; any transport or HTTP failure becomes the failure message.</summary>
    private async Task<string?> SimulationFailureAsync(byte[] unsignedTransaction, CancellationToken ct)
    {
        try
        {
            using var content = new ByteArrayContent(SimulateRequestBody(unsignedTransaction));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/msgpack");
            using var response = await AlgodHttpClient.PostAsync("/v2/transactions/simulate", content, ct);
            if (!response.IsSuccessStatusCode)
                return $"Algod simulate returned HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}";
            using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return SimulationFailureMessage(result.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { return "Algod simulate failed: " + ex.Message; }
    }

    /// <summary>Msgpack SimulateRequest: {"allow-empty-signatures":true,"txn-groups":[{"txns":[{"txn":&lt;tx&gt;}]}]} with no signature.</summary>
    internal static byte[] SimulateRequestBody(byte[] unsignedTransaction)
    {
        var header = new List<byte> { 0x82 };
        header.AddRange(MessagePackString("allow-empty-signatures"));
        header.Add(0xc3);
        header.AddRange(MessagePackString("txn-groups"));
        header.AddRange([0x91, 0x81]);
        header.AddRange(MessagePackString("txns"));
        header.AddRange([0x91, 0x81]);
        header.AddRange(MessagePackString("txn"));
        return [.. header, .. unsignedTransaction];
    }

    /// <summary>MessagePack fixstr: one length byte, so only strings under 32 bytes are encodable.</summary>
    private static byte[] MessagePackString(string value)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value.Length, 31);
        return [(byte)(0xa0 | value.Length), .. Encoding.ASCII.GetBytes(value)];
    }

    /// <summary>Returns the first group's failure-message, or null when every transaction would pass.</summary>
    internal static string? SimulationFailureMessage(JsonElement root)
        => root.TryGetProperty("txn-groups", out var groups) && groups.ValueKind == JsonValueKind.Array
            && groups.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } group
            && group.TryGetProperty("failure-message", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString() : null;

    /// <inheritdoc/>
    public async Task<AZOAResult<FungibleCreationObservation>> FindFungibleCreationByReplayKeyAsync(FungibleCreationIntent intent, CancellationToken ct = default)
    {
        var lease = FungibleCreationIdentity.ReplayKeyBytes(intent);
        if (lease is null || !ValidateAddressFormat(intent.CreatorAddress) || IndexerHttpClient is not { } indexer)
            return AZOAResult<FungibleCreationObservation>.Failure("A replay key, a creator and an authoritative indexer are required.");
        var parameters = await ValidatedTransactionParametersAsync(ct);
        var protocolIdentity = "algorand:" + parameters.GenesisHashB64;
        var wantedLease = Convert.ToBase64String(lease);
        string? next = null;
        for (var page = 0; page < MaxReplayLookupPages; page++)
        {
            var url = $"/v2/transactions?address={Uri.EscapeDataString(intent.CreatorAddress)}&address-role=sender&tx-type=acfg&limit=1000"
                + (next is null ? "" : "&next=" + Uri.EscapeDataString(next));
            using var response = await indexer.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("transactions", out var transactions) || transactions.ValueKind != JsonValueKind.Array)
                return AZOAResult<FungibleCreationObservation>.Failure("Indexer returned malformed creation history.");
            foreach (var receipt in transactions.EnumerateArray())
            {
                if (!receipt.TryGetProperty("lease", out var leaseProperty) || leaseProperty.GetString() != wantedLease
                    || !receipt.TryGetProperty("created-asset-index", out var created) || !created.TryGetUInt64(out var asset) || asset == 0) continue;
                var round = receipt.TryGetProperty("confirmed-round", out var confirmed) && confirmed.TryGetUInt64(out var value) ? value : 0;
                return AZOAResult<FungibleCreationObservation>.Success(new("Confirmed", receipt.GetProperty("id").GetString() ?? "", protocolIdentity,
                    asset.ToString(CultureInfo.InvariantCulture), round.ToString(CultureInfo.InvariantCulture), receipt.GetRawText()));
            }
            if (!AlgorandIndexerTxidLookup.HasContinuation(root)) return AZOAResult<FungibleCreationObservation>.Success(new("Absent", "", protocolIdentity));
            next = root.GetProperty("next-token").GetString();
        }
        return AZOAResult<FungibleCreationObservation>.Success(new("NeedsOperator", "", protocolIdentity));
    }

    private const int MaxReplayLookupPages = 20;
}
