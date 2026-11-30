// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_order_line", Aggregate = "Order line (spec 9)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("work_id and attributed_payee_id are frozen from the catalog item at order time.")]
[Slice("commerce")]
[Index("commerce_order_line_no", Fields = new[] { "order_id", "line_no" }, Unique = true)]
public sealed partial class CommerceOrderLine : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_order_line";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [References(typeof(CommerceOrder), Optional = false)] public string OrderId { get; set; } = string.Empty;
    [Assert("$value >= 1")] public long LineNo { get; set; }
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string ProductRef { get; set; } = string.Empty;
    [References(typeof(CommercePayee), Optional = true)] public string? PayeeId { get; set; }
    [Assert("$value >= 1")] public long Quantity { get; set; }
    [Assert(CommerceAsserts.Money)] public long UnitMinor { get; set; }
    [Assert(CommerceAsserts.Money)] public long AmountMinor { get; set; }
    [Assert(CommerceAsserts.Usd)] [Default("\"USD\"")] public string Currency { get; set; } = "USD";
    public string? WorkId { get; set; }
    [References(typeof(CommercePayee), Optional = true)] public string? AttributedPayeeId { get; set; }
}
