// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_payment_claim", Aggregate = "Claim before Stripe call (I1)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("One claim per order; token-bound key azoa-cx-<kind>-<rowId>-<creationToken>.")]
[Slice("commerce")]
[Index("commerce_payment_claim_order", Fields = new[] { "order_id" }, Unique = true)]
[Index("commerce_payment_claim_intent", Fields = new[] { "environment", "stripe_account_id", "stripe_payment_intent_id" }, Unique = true)]
public sealed partial class CommercePaymentClaim : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_payment_claim";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [References(typeof(CommerceOrder), Optional = false)] public string OrderId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string CreationToken { get; set; } = string.Empty;
    [Inside("claimed", "created", "abandoned")] [Default("\"claimed\"")] public string Status { get; set; } = "claimed";
    public string? StripeCheckoutSessionId { get; set; }
    public string? StripePaymentIntentId { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
