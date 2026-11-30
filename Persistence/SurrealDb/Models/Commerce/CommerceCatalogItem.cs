// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_catalog_item", Aggregate = "Catalog item (spec 9)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("work_id and attributed_payee_id are the nullable attribution seam (O30): stored, read by no allocation.")]
[Slice("commerce")]
[Index("commerce_catalog_item_ref", Fields = new[] { "sub_product_id", "environment", "product_ref" }, Unique = true)]
public sealed partial class CommerceCatalogItem : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_catalog_item";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string ProductRef { get; set; } = string.Empty;
    [References(typeof(CommercePayee), Optional = true)] public string? PayeeId { get; set; }
    [Assert(CommerceAsserts.Money)] public long UnitMinor { get; set; }
    [Assert(CommerceAsserts.Usd)] [Default("\"USD\"")] public string Currency { get; set; } = "USD";
    public string? TaxCode { get; set; }
    [Inside("goods", "security_like", "token", "share", "ico_like", "crowdfunding")] [Default("\"goods\"")] public string ItemClass { get; set; } = "goods";
    public string? WorkId { get; set; }
    [References(typeof(CommercePayee), Optional = true)] public string? AttributedPayeeId { get; set; }
    [Default("true")] public bool Active { get; set; } = true;
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
