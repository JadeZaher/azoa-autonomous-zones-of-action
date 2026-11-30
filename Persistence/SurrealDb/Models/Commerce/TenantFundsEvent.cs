// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("tenant_funds_event", Aggregate = "Tenant sub-balance ledger (spec 9.11)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Signed minor units; hash chain per (sub_product, environment, source_type).")]
[Slice("commerce")]
[Index("tenant_funds_event_ref", Fields = new[] { "sub_product_id", "environment", "kind", "stripe_ref" }, Unique = true)]
[Index("tenant_funds_event_chain", Fields = new[] { "sub_product_id", "environment", "source_type", "sequence" }, Unique = true)]
public sealed partial class TenantFundsEvent : ISurrealRecord
{
    public const string SchemaNameConst = "tenant_funds_event";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Inside("card")] [Default("\"card\"")] public string SourceType { get; set; } = "card";
    [Assert("$value >= 1")] public long Sequence { get; set; }
    [Inside("charge_pending", "charge_available", "dispute_reinstated", "dispute_fee_returned", "reversal_in", "refund_failed_return", "setoff_credit", "setoff_reversal_credit", "processor_fee", "refund", "refund_advance", "dispute_withdrawn", "dispute_fee", "transfer_out", "setoff_debit", "setoff_reversal_debit", "connect_reserve", "connect_collection", "reversal_shortfall", "tax_liability", "tax_liability_tenant", "refund_advance_repaid", "reserve_hold", "reserve_release", "rounding_residue", "operator_adjust")] public string Kind { get; set; } = string.Empty;
    [Assert(CommerceAsserts.SignedMoney)] public long AmountMinor { get; set; }
    [Required(NotEmpty = true)] public string StripeRef { get; set; } = string.Empty;
    public string? PrevHash { get; set; }
    [Required(NotEmpty = true)] public string Hash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
