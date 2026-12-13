using System.Globalization;
using System.Net.Http.Headers;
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
        if (!ValidFungibleIntent(intent) || IndexerHttpClient is null
            || (intent.SigningContext.IsPlatform && intent.CreatorAddress != ResolvePlatformAddress()))
            return AZOAResult<FungibleCreationPreview>.Failure("Valid creation intent and an authoritative indexer are required.");
        var parameters = await ValidatedTransactionParametersAsync(ct);
        var tx = BuildFungibleTransaction(intent, parameters);
        tx.Fee = AvmFee(tx, parameters);
        tx.Fee = AvmFee(tx, parameters);
        if (FungibleCreationIdentity.ExceedsFeeCap(intent, tx.Fee!.Value))
            return AZOAResult<FungibleCreationPreview>.Failure("Network fee exceeds the creation fee cap.");
        using var content = new ByteArrayContent(SimulateRequestBody(AlgorandEncoder.EncodeToMsgPackOrdered(tx)));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/msgpack");
        using var response = await AlgodHttpClient.PostAsync("/v2/transactions/simulate", content, ct);
        response.EnsureSuccessStatusCode();
        using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var failure = SimulationFailureMessage(result.RootElement);
        var rounds = tx.LastValid!.Value - tx.FirstValid!.Value;
        return AZOAResult<FungibleCreationPreview>.Success(new FungibleCreationPreview(failure is null, failure,
            tx.Fee.Value.ToString(CultureInfo.InvariantCulture), "100000", NativeCurrencyCode, NativeCurrencyDecimals,
            tx.FirstValid.Value.ToString(CultureInfo.InvariantCulture), tx.LastValid.Value.ToString(CultureInfo.InvariantCulture),
            DateTimeOffset.UtcNow.AddSeconds(rounds * ApproximateSecondsPerRound),
            new FungibleCreationAssetFields(intent.Name, intent.UnitName, intent.TotalBaseUnits, intent.Decimals, intent.DefaultFrozen,
                intent.ManagerAddress, intent.ReserveAddress, intent.FreezeAddress, intent.ClawbackAddress, intent.ReplayKeyHex)));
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

    private static byte[] MessagePackString(string value) => [(byte)(0xa0 | value.Length), .. System.Text.Encoding.ASCII.GetBytes(value)];

    /// <summary>Returns the first group's failure-message, or null when every transaction would pass.</summary>
    internal static string? SimulationFailureMessage(JsonElement root)
        => root.TryGetProperty("txn-groups", out var groups) && groups.ValueKind == JsonValueKind.Array
            && groups.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } group
            && group.TryGetProperty("failure-message", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString() : null;
}
