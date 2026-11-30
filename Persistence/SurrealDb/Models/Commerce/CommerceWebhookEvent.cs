// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_webhook_event", Aggregate = "Webhook inbox (spec 8.4)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Duplicate delivery is refused by the unique key; ownership comes from AZOA rows, never the body.")]
[Slice("commerce")]
[Index("commerce_webhook_event_inbox", Fields = new[] { "environment", "stripe_account_id", "stripe_event_id" }, Unique = true)]
public sealed partial class CommerceWebhookEvent : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_webhook_event";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = true)] public string? BindingId { get; set; }
    [Required(NotEmpty = true)] public string StripeEventId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string EventType { get; set; } = string.Empty;
    [Inside("received", "processed", "ignored_wrong_mode", "quarantined_foreign", "failed")] [Default("\"received\"")] public string Status { get; set; } = "received";
    public DateTimeOffset ReceivedAt { get; set; }
}
