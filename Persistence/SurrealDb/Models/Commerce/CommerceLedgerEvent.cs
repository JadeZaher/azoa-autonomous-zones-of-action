// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_ledger_event", Aggregate = "Payee ledger (spec 9.1)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Hash-chained per (sub_product, environment); idempotency_key makes a replay a no-op.")]
[Slice("commerce")]
[Index("commerce_ledger_event_chain", Fields = new[] { "sub_product_id", "environment", "sequence" }, Unique = true)]
[Index("commerce_ledger_event_key", Fields = new[] { "sub_product_id", "environment", "idempotency_key" }, Unique = true)]
public sealed partial class CommerceLedgerEvent : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_ledger_event";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Assert("$value >= 1")] public long Sequence { get; set; }
    [Inside("accrued", "held", "released", "instructed", "transferred", "transfer_reversed", "refund_debit", "debt_opened", "debt_settled", "debt_written_off", "reversal_shortfall", "operator_adjust")] public string Kind { get; set; } = string.Empty;
    [References(typeof(CommercePayee), Optional = true)] public string? PayeeId { get; set; }
    [References(typeof(CommerceEarning), Optional = true)] public string? EarningId { get; set; }
    [References(typeof(CommerceOrder), Optional = true)] public string? OrderId { get; set; }
    [Assert(CommerceAsserts.SignedMoney)] public long AmountMinor { get; set; }
    [Required(NotEmpty = true)] public string IdempotencyKey { get; set; } = string.Empty;
    public string? PrevHash { get; set; }
    [Required(NotEmpty = true)] public string Hash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
