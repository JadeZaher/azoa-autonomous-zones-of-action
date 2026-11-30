// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("payout_batch", Aggregate = "Payout batch (spec 9.8)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Approved in parts; the digest is re-derived at send.")]
[Slice("commerce")]
[Index("payout_batch_scope", Fields = new[] { "sub_product_id", "environment", "status" })]
public sealed partial class PayoutBatch : ISurrealRecord
{
    public const string SchemaNameConst = "payout_batch";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Inside("draft", "approved", "sending", "complete", "canceled")] [Default("\"draft\"")] public string Status { get; set; } = "draft";
    public string? Digest { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
