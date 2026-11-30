// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_payment", Aggregate = "Captured payment (spec 9)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Keyed by the Stripe account as well as the PaymentIntent (I16).")]
[Slice("commerce")]
[Index("commerce_payment_intent", Fields = new[] { "environment", "stripe_account_id", "stripe_payment_intent_id" }, Unique = true)]
[Index("commerce_payment_order", Fields = new[] { "order_id" })]
public sealed partial class CommercePayment : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_payment";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [References(typeof(CommerceOrder), Optional = false)] public string OrderId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripePaymentIntentId { get; set; } = string.Empty;
    public string? StripeChargeId { get; set; }
    [Assert(CommerceAsserts.Money)] public long AmountMinor { get; set; }
    [Assert(CommerceAsserts.Money)] public long FeeMinor { get; set; }
    [Assert(CommerceAsserts.Usd)] [Default("\"USD\"")] public string Currency { get; set; } = "USD";
    public string? BalanceTransactionId { get; set; }
    public DateTimeOffset? AvailableOn { get; set; }
    [Inside("paid", "partially_refunded", "refunded", "disputed")] [Default("\"paid\"")] public string Status { get; set; } = "paid";
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
