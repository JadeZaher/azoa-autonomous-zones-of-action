// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_earning", Aggregate = "Payee earning (spec 9)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("One earning per allocation; release is blocked by an open refund.")]
[Slice("commerce")]
[Index("commerce_earning_allocation", Fields = new[] { "allocation_id" }, Unique = true)]
[Index("commerce_earning_payee", Fields = new[] { "payee_id", "status" })]
public sealed partial class CommerceEarning : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_earning";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [References(typeof(CommerceAllocation), Optional = false)] public string AllocationId { get; set; } = string.Empty;
    [References(typeof(CommerceOrder), Optional = false)] public string OrderId { get; set; } = string.Empty;
    [References(typeof(CommercePayee), Optional = false)] public string PayeeId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Assert(CommerceAsserts.Money)] public long AmountMinor { get; set; }
    [Inside("accrued", "held", "releasable", "instructed", "paid", "reversed")] [Default("\"accrued\"")] public string Status { get; set; } = "accrued";
    public DateTimeOffset? ReleaseAfter { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
