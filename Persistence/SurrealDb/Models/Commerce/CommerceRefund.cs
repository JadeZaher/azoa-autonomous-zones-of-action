// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_refund", Aggregate = "Refund (spec 9.3)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("awaiting_funds and awaiting_credentials are waiting states: recorded, nothing sent.")]
[Slice("commerce")]
[Index("commerce_refund_request", Fields = new[] { "order_id", "request_key" }, Unique = true)]
[Index("commerce_refund_stripe", Fields = new[] { "environment", "stripe_account_id", "stripe_refund_id" }, Unique = true)]
public sealed partial class CommerceRefund : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_refund";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [References(typeof(CommerceOrder), Optional = false)] public string OrderId { get; set; } = string.Empty;
    [References(typeof(CommercePayment), Optional = false)] public string PaymentId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string RequestKey { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string CreationToken { get; set; } = string.Empty;
    [Assert(CommerceAsserts.Money)] public long AmountMinor { get; set; }
    [Inside("requested", "awaiting_funds", "awaiting_credentials", "pending", "succeeded", "failed", "canceled")] [Default("\"requested\"")] public string Status { get; set; } = "requested";
    public string? StripeRefundId { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
