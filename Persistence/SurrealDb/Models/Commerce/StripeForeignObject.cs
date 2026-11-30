// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using System.Text.Json;
using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("stripe_foreign_object", Aggregate = "Quarantined foreign Stripe object (spec 8.4)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Objects with no AZOA row are counted, never acted on.")]
[Slice("commerce")]
[Index("stripe_foreign_object_ref", Fields = new[] { "environment", "stripe_account_id", "stripe_id" }, Unique = true)]
public sealed partial class StripeForeignObject : ISurrealRecord
{
    public const string SchemaNameConst = "stripe_foreign_object";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string ObjectType { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeId { get; set; } = string.Empty;
    [Column(Flexible = true)] public JsonElement? Hints { get; set; }
    public DateTimeOffset FirstSeen { get; set; }
    [Assert("$value >= 1")] [Default("1")] public long Count { get; set; } = 1;
}
