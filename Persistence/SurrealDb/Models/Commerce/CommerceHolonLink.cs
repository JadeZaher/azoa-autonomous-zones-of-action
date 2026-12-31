// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_holon_link", Aggregate = "Commerce entity to holon projection link (spec 7.1)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Explicit mapping between a commerce domain entity and its projected holon node. Authority stays on the commerce tables; holons are projections.")]
[Slice("commerce")]
[Index("commerce_holon_link_entity", Fields = new[] { "entity_kind", "entity_id", "environment" }, Unique = true)]
[Index("commerce_holon_link_holon", Fields = new[] { "holon_id" })]
[Index("commerce_holon_link_scope", Fields = new[] { "broker_id", "sub_product_id", "environment", "entity_kind" })]
public sealed partial class CommerceHolonLink : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_holon_link";
    public string SchemaName => SchemaNameConst;

    [Id] public string Id { get; set; } = string.Empty;
    [Inside("broker", "sub_product", "payee", "hold", "subscription")] public string EntityKind { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string EntityId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string BrokerId { get; set; } = string.Empty;
    public string? SubProductId { get; set; }
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(Holon), Optional = false)] public string HolonId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string HolonType { get; set; } = string.Empty;
    [References(typeof(Holon), Optional = true)] public string? ParentHolonId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
