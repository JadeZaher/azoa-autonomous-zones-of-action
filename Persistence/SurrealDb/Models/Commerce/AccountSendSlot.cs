// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("account_send_slot", Aggregate = "Per-Stripe-account send slot (spec 9.8)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("The broker account's row is the node slot.")]
[Slice("commerce")]
[Index("account_send_slot_account", Fields = new[] { "environment", "stripe_account_id" }, Unique = true)]
public sealed partial class AccountSendSlot : ISurrealRecord
{
    public const string SchemaNameConst = "account_send_slot";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    public string? Holder { get; set; }
    [Assert(CommerceAsserts.Money)] public long ReservedMinor { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
}
