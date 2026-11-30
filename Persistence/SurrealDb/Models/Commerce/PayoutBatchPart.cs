// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("payout_batch_part", Aggregate = "Payout batch part (spec 9.8)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("At most 50 lines and 64 KiB per approved part.")]
[Slice("commerce")]
[Index("payout_batch_part_no", Fields = new[] { "batch_id", "part_no" }, Unique = true)]
public sealed partial class PayoutBatchPart : ISurrealRecord
{
    public const string SchemaNameConst = "payout_batch_part";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [References(typeof(PayoutBatch), Optional = false)] public string BatchId { get; set; } = string.Empty;
    [Assert("$value >= 1")] public long PartNo { get; set; }
    [Inside("held", "approved", "sending", "sent", "canceled")] [Default("\"held\"")] public string Status { get; set; } = "held";
    [Assert("$value >= 0 AND $value <= 50")] public long LineCount { get; set; }
    [Assert("$value >= 0 AND $value <= 65536")] public long DetailBytes { get; set; }
    public string? ApprovedDigest { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
