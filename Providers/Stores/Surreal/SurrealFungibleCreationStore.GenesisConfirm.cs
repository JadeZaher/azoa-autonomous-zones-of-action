using System.Text.Json;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

public sealed partial class SurrealFungibleCreationStore
{
    /// <inheritdoc/>
    public async Task<FungibleCreationOperation?> RecordReplayConfirmedAsync(FungibleCreationOperation expected,
        FungibleCreationObservation observation, CancellationToken ct = default)
    {
        if (expected.State is not ("AwaitingConsent" or "Admitted" or "Preparing") || expected.PreparedJson is not null
            || Command(expected).GenesisAuthority is null || observation is not { Verdict: "Confirmed", AssetId: { Length: > 0 }, EvidenceJson: { Length: > 0 } }
            || string.IsNullOrWhiteSpace(observation.TransactionId)) return null;
        var mutation = SurrealWriter.UpdateOnly<FungibleCreationOperation>(expected.Id)
            .Where(row => row.Version == expected.Version && row.State == expected.State && row.RequestHash == expected.RequestHash
                && row.IntentJson == expected.IntentJson && row.PreparedJson == expected.PreparedJson && row.HistoryJson == expected.HistoryJson)
            .Set(row => row.State, "Confirmed").Set(row => row.Version, expected.Version + 1)
            .Set(row => row.AssetId, observation.AssetId).Set(row => row.ObservationJson, JsonSerializer.Serialize(observation))
            .Set(row => row.Detail, "The replay-key lookup found this genesis already on chain; recorded without a new transaction.")
            .Set(row => row.UpdatedAt, DateTimeOffset.UtcNow);
        try
        {
            var response = await executor.ExecuteAsync(mutation.Build(), ct);
            response.EnsureAllOk();
            return response.GetValues<FungibleCreationOperation>(0).SingleOrDefault();
        }
        catch (SurrealStatementException exception) when (IsConflict(exception)) { return null; }
    }
}
