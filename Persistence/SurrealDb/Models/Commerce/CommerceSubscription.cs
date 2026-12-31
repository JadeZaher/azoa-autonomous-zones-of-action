// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_subscription", Aggregate = "Commerce subscription", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Tracks recurring subscription checkout and lifecycle state. Unique indexes on stripe_subscription_id and stripe_checkout_session_id are partial until Stripe assigns those ids.")]
[Slice("commerce")]
[Index("commerce_subscription_stripe_id", Fields = new[] { "environment", "stripe_account_id", "stripe_subscription_id" }, Unique = true)]
[Index("commerce_subscription_checkout_session", Fields = new[] { "environment", "stripe_account_id", "stripe_checkout_session_id" }, Unique = true)]
[Index("commerce_subscription_external_ref", Fields = new[] { "broker_id", "sub_product_id", "environment", "external_reference_id" }, Unique = true)]
[Index("commerce_subscription_scope", Fields = new[] { "sub_product_id", "environment", "status" })]
public sealed partial class CommerceSubscription : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_subscription";
    public string SchemaName => SchemaNameConst;

    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string BrokerId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string ExternalReferenceId { get; set; } = string.Empty;
    public string? StripeSubscriptionId { get; set; }
    public string? StripeCheckoutSessionId { get; set; }
    public string? StripeCustomerId { get; set; }
    public string? PriceId { get; set; }
    [Inside(
        "pending",
        "incomplete",
        "incomplete_expired",
        "trialing",
        "active",
        "past_due",
        "canceled",
        "unpaid",
        "paused")]
    [Default("\"pending\"")]
    public string Status { get; set; } = "pending";
    [Assert(CommerceAsserts.Money)] public long AmountMinor { get; set; }
    [Required(NotEmpty = true)] [Default("\"usd\"")] public string Currency { get; set; } = "usd";
    [References(typeof(CommercePayee), Optional = true)] public string? PayeeId { get; set; }
    [Default("false")] public bool CancelAtPeriodEnd { get; set; }
    public DateTimeOffset? CurrentPeriodEnd { get; set; }
    public string? HolonId { get; set; }
    public string? LastError { get; set; }
    [Default("0")] public long Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
