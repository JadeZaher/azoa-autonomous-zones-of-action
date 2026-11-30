// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("payout_instruction", Aggregate = "Payout instruction (spec 3.4, 9.8)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Claimed as sending before the Stripe call; an ambiguous outcome stays sending until find-first.")]
[Slice("commerce")]
[Index("payout_instruction_part_payee", Fields = new[] { "part_id", "payee_id" }, Unique = true)]
[Index("payout_instruction_transfer", Fields = new[] { "environment", "stripe_account_id", "stripe_transfer_id" }, Unique = true)]
public sealed partial class PayoutInstruction : ISurrealRecord
{
    public const string SchemaNameConst = "payout_instruction";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [References(typeof(PayoutBatchPart), Optional = false)] public string PartId { get; set; } = string.Empty;
    [References(typeof(CommercePayee), Optional = false)] public string PayeeId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Assert(CommerceAsserts.Money)] public long AmountMinor { get; set; }
    [Required(NotEmpty = true)] public string CreationToken { get; set; } = string.Empty;
    [Inside("pending", "failed", "sending", "paid", "voided")] [Default("\"pending\"")] public string Status { get; set; } = "pending";
    public string? StripeTransferId { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
