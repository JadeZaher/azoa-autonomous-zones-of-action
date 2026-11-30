// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_allocation", Aggregate = "Allocation of a captured payment (spec 9)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Parties sum to the captured amount; enforced by the allocator, not the schema.")]
[Slice("commerce")]
[Index("commerce_allocation_order", Fields = new[] { "order_id" })]
public sealed partial class CommerceAllocation : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_allocation";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [References(typeof(CommerceOrder), Optional = false)] public string OrderId { get; set; } = string.Empty;
    [References(typeof(CommerceOrderLine), Optional = true)] public string? OrderLineId { get; set; }
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Inside("payee", "platform", "affiliate", "tax", "processor_fee", "royalty")] public string Party { get; set; } = string.Empty;
    [References(typeof(CommercePayee), Optional = true)] public string? PayeeId { get; set; }
    [Assert(CommerceAsserts.Money)] public long AmountMinor { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
