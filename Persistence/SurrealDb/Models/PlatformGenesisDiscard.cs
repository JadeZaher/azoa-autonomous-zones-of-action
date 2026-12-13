using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

/// <summary>Audit receipt of an operator discarding a platform genesis claim that never reached the chain; see Services/Fungible/AGENTS.md §genesis-discard.</summary>
[SurrealTable("platform_genesis_discard", Aggregate = "Fungible creation", Guardrail = "G6 SCHEMAFULL; one discard receipt per creation operation")]
[Slice("wallet_nft")]
[Index("platform_genesis_discard_operation", Fields = new[] { "operation_id" }, Unique = true)]
public partial class PlatformGenesisDiscard : ISurrealRecord
{
    public const string SchemaNameConst = "platform_genesis_discard";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    public string OperationId { get; set; } = string.Empty;
    public string PlatformTokenId { get; set; } = string.Empty;
    public string ActorId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string RequestHash { get; set; } = string.Empty;
    /// <summary>The frozen platform_token definition that was removed, as JSON.</summary>
    public string PreviousDefinitionJson { get; set; } = string.Empty;
    public long ExpectedVersion { get; set; }
    public DateTimeOffset DiscardedAt { get; set; }
}
