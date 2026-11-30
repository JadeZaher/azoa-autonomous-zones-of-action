// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using System.Text.Json;
using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_policy", Aggregate = "Immutable policy version (spec 7.1)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Hash-chained body per (sub_product, version).")]
[Slice("commerce")]
[Index("commerce_policy_version", Fields = new[] { "sub_product_id", "policy_version" }, Unique = true)]
public sealed partial class CommercePolicy : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_policy";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Assert("$value >= 1")] public long PolicyVersion { get; set; }
    [Column(Flexible = true)] public JsonElement? Body { get; set; }
    [Required(NotEmpty = true)] public string Hash { get; set; } = string.Empty;
    public string? PrevHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
