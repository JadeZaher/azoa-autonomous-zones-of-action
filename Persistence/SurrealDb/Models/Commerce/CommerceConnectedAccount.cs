// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_connected_account", Aggregate = "Connected account per person/entity per platform account (spec 7.3)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Shared by all payees of one subject on one Stripe platform account.")]
[Slice("commerce")]
[Index("commerce_connected_account_stripe", Fields = new[] { "environment", "platform_account_id", "stripe_account_id" }, Unique = true)]
[Index("commerce_connected_account_subject", Fields = new[] { "environment", "platform_account_id", "subject" }, Unique = true)]
public sealed partial class CommerceConnectedAccount : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_connected_account";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string PlatformAccountId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string Subject { get; set; } = string.Empty;
    [Inside("pending", "approved", "rejected")] [Default("\"pending\"")] public string IdentityStatus { get; set; } = "pending";
    [Inside("inactive", "active", "restricted")] [Default("\"inactive\"")] public string CapabilityStatus { get; set; } = "inactive";
    public DateTimeOffset? PayableAfter { get; set; }
    [Default("false")] public bool Hold { get; set; } = false;
    public string? HoldReason { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
