// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_hold", Aggregate = "Manual-capture card hold (escrow)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Keyed by (environment, stripe_account_id, payment_intent_id) for ownership lookups and by (broker_id, sub_product_id, environment, external_reference_id) for idempotent creation.")]
[Slice("commerce")]
[Index("commerce_hold_intent", Fields = new[] { "environment", "stripe_account_id", "payment_intent_id" }, Unique = true)]
[Index("commerce_hold_external_ref", Fields = new[] { "broker_id", "sub_product_id", "environment", "external_reference_id" }, Unique = true)]
[Index("commerce_hold_scope", Fields = new[] { "sub_product_id", "environment", "status" })]
public sealed partial class CommerceHold : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_hold";
    public string SchemaName => SchemaNameConst;

    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string BrokerId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string ExternalReferenceId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string PaymentIntentId { get; set; } = string.Empty;
    public string? ChargeId { get; set; }
    public string? CustomerId { get; set; }
    [Assert(CommerceAsserts.Money)] public long AmountMinor { get; set; }
    [Assert(CommerceAsserts.Money)] [Default("0")] public long CapturedMinor { get; set; }
    [Assert(CommerceAsserts.Money)] [Default("0")] public long RefundedMinor { get; set; }
    [Assert(CommerceAsserts.Money)] [Default("0")] public long TransferredMinor { get; set; }
    [Required(NotEmpty = true)] [Default("\"usd\"")] public string Currency { get; set; } = "usd";
    [Inside(
        "requires_payment_method",
        "requires_confirmation",
        "requires_action",
        "processing",
        "requires_capture",
        "captured",
        "partially_refunded",
        "refunded",
        "canceled",
        "disputed",
        "failed")]
    [Default("\"requires_payment_method\"")]
    public string Status { get; set; } = "requires_payment_method";
    [References(typeof(CommercePayee), Optional = true)] public string? PayeeId { get; set; }
    public string? HolonId { get; set; }
    public string? TransferGroup { get; set; }
    public string? LastError { get; set; }
    [Default("0")] public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}
