// SPDX-License-Identifier: UNLICENSED
// Hand-authored SurrealDB POCO for the commerce_relates_holon RELATE-edge table.

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_relates_holon",
    Aggregate = "Commerce holon graph RELATE edges (spec 7.1)",
    Guardrail = "G6 SCHEMAFULL; native RELATION table connecting projected commerce holons for graph traversal.")]
[SurrealNote("Mirrors parent/peer projections between Commerce* holons using native SurrealDB RELATION edges. Modeled after executes/forked_from.")]
[Slice("commerce")]
[RelateEdge(typeof(Holon), typeof(Holon))]
[Index("commerce_relates_holon_unique", Fields = new[] { "in", "out", "kind" }, Unique = true)]
public sealed partial class CommerceRelatesHolon : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_relates_holon";
    public string SchemaName => SchemaNameConst;

    [FieldGroup("RELATION holon -> holon (commerce graph projection edge).")]
    public string In { get; set; } = string.Empty;

    public string Out { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string Kind { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}
