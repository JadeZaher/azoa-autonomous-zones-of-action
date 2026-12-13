using System.Text.Json;
using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

public sealed partial class SurrealFungibleCreationStore
{
    /// <inheritdoc/>
    public async Task<FungibleCreationOperation?> DiscardGenesisAsync(string id, FungibleGenesisDiscardRequest request,
        SigningCredentialWitness credential, CancellationToken ct = default)
    {
        var row = await GetAsync(id, ct);
        if (row is null || row.ActorUserId != credential.ActorUserId.ToString("N") || row.TenantId is not null) return null;
        var command = JsonSerializer.Deserialize<FungibleCreationCommand>(row.RequestJson);
        if (command?.GenesisAuthority is not { } purpose) return null;

        var receiptId = CanonicalJson.Hash(new { Domain = "platform-genesis-discard-v1", Operation = id });
        var requestHash = CanonicalJson.Hash(new { Domain = "platform-genesis-discard-v1", Operation = id, request.Version, request.Reason });
        var prior = await executor.QuerySingleAsync<PlatformGenesisDiscard>(SurrealQuery<PlatformGenesisDiscard>.Key(receiptId), ct);
        // Replay: the exact same request returns the cancelled operation; anything else against a discarded claim is refused.
        if (prior is not null) return prior.RequestHash == requestHash && row.State == "Cancelled" ? row : null;

        if (row.Version != request.Version || !IsDiscardable(row)) return null;
        var pending = await executor.QuerySingleAsync<PlatformToken>(SurrealQuery<PlatformToken>.Key(purpose.PlatformTokenId), ct);
        if (pending is null || pending.Status != PlatformToken.StatusPending || pending.AssetId is not null
            || pending.GenesisOperationKey != purpose.GenesisOperationKey
            || pending.CreationOperationId != id) return null;

        var fence = PlatformGenesisFence.Operator(credential);
        if (fence is null) return null;
        var now = DateTimeOffset.UtcNow;
        var receipt = new PlatformGenesisDiscard
        {
            Id = receiptId, OperationId = id, PlatformTokenId = pending.Id, ActorId = row.ActorUserId, Reason = request.Reason, RequestHash = requestHash,
            PreviousDefinitionJson = JsonSerializer.Serialize(new
            {
                pending.Id, pending.Chain, pending.Network, pending.Name, pending.UnitName, pending.Decimals, pending.TotalSupply, pending.ReserveAddress,
                pending.GenesisOperationKey, pending.GenesisUserId, pending.LastFailureReason, pending.Version, pending.ClaimedAt,
            }),
            ExpectedVersion = row.Version, DiscardedAt = now,
        };
        // raw: operation cancel, definition retirement and audit receipt commit together or not at all; each guard is CAS on the state we read.
        var statements = new List<SurrealQuery> { SurrealQuery.Of("BEGIN") };
        statements.AddRange(fence);
        statements.Add(SurrealGeneratedStatementScope.Assign(SurrealWriter.UpdateOnly<FungibleCreationOperation>(id)
            .Where(current => current.Version == row.Version && current.State == row.State && current.RequestHash == row.RequestHash
                && current.PreparedJson == row.PreparedJson && current.ObservationJson == row.ObservationJson && current.AssetId == null
                && current.Generation == row.Generation && current.HistoryJson == row.HistoryJson)
            .Set(current => current.State, "Cancelled").Set(current => current.Version, row.Version + 1)
            .Set(current => current.Detail, "Genesis claim discarded before any chain effect; the frozen definition was retired.")
            .Set(current => current.UpdatedAt, now).Build(), "genesis_discard_operation", "_genesis_discard_result"));
        statements.Add(SurrealQuery.Of("IF $_genesis_discard_result = NONE { THROW 'GENESIS_NOT_DISCARDABLE' }"));
        // No authority, projection or reserve ledger may already reference this operation or network: that is issuance evidence.
        statements.Add(SurrealQuery.Of("""
            IF array::len((SELECT id FROM fungible_asset_authority WHERE operation_id = $_genesis_discard_operation)) > 0
                OR (SELECT id FROM ONLY type::record('fungible_creation_projection', $_genesis_discard_operation)) != NONE
                OR array::len((SELECT id FROM platform_reserve_ledger WHERE chain = $_genesis_discard_chain AND network = $_genesis_discard_network)) > 0
                { THROW 'GENESIS_NOT_DISCARDABLE' }
            """).WithParam("_genesis_discard_operation", id).WithParam("_genesis_discard_chain", pending.Chain)
            .WithParam("_genesis_discard_network", pending.Network));
        statements.Add(SurrealQuery.Of("""
            LET $_genesis_discard_definition = (DELETE ONLY type::record('platform_token', $_genesis_discard_token) WHERE status = 'Pending'
                AND asset_id = NONE AND genesis_operation_key = $_genesis_discard_key AND version = $_genesis_discard_version
                AND creation_operation_id = $_genesis_discard_operation RETURN BEFORE)
            """).WithParam("_genesis_discard_token", pending.Id).WithParam("_genesis_discard_key", pending.GenesisOperationKey)
            .WithParam("_genesis_discard_version", pending.Version).WithParam("_genesis_discard_operation", id));
        statements.Add(SurrealQuery.Of("IF $_genesis_discard_definition = NONE { THROW 'GENESIS_NOT_DISCARDABLE' }"));
        statements.Add(SurrealGeneratedStatementScope.Apply(SurrealWriter.Create(receipt), "genesis_discard_receipt"));
        statements.Add(SurrealQuery.Of("COMMIT"));
        var transaction = SurrealQuery.Combine(statements.ToArray());
        try
        {
            await SurrealTransientConflict.RetryOnConflictAsync(async () =>
            {
                var response = await executor.ExecuteAsync(transaction, ct);
                response.EnsureAllOk();
                return response;
            }, ct);
            return await GetAsync(id, ct);
        }
        catch (SurrealStatementException exception) when (IsConflict(exception) || exception.Message.Contains("GENESIS_NOT_DISCARDABLE", StringComparison.Ordinal)
            || exception.Message.Contains(PlatformGenesisFence.FailureMarker, StringComparison.Ordinal))
        {
            prior = await executor.QuerySingleAsync<PlatformGenesisDiscard>(SurrealQuery<PlatformGenesisDiscard>.Key(receiptId), ct);
            return prior?.RequestHash == requestHash ? await GetAsync(id, ct) : null;
        }
    }

    /// <summary>Unsent (AwaitingConsent, or Admitted before any preparation) or authoritatively absent (indexer ExpiredAbsent proof); Prepared or later is otherwise refused.</summary>
    private static bool IsDiscardable(FungibleCreationOperation row)
        => row.AssetId is null && (row.State is "AwaitingConsent" or "Admitted"
            ? row.PreparedJson is null && row.ObservationJson is null
            : row.State == "FailedNoEffect" && HasNoEffectProof(row));
}
