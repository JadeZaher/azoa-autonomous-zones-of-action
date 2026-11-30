// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using System.Text.Json;
using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("sub_product_state", Aggregate = "Sub-product authority row (spec 7.1)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("CAS authority for lifecycle, active policy and switches; the holon is a projection.")]
[Slice("commerce")]
[Index("sub_product_state_sub_product", Fields = new[] { "sub_product_id" }, Unique = true)]
public sealed partial class SubProductState : ISurrealRecord
{
    public const string SchemaNameConst = "sub_product_state";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("registered", "configuring", "verifying", "test", "live", "frozen", "offboarding", "offboarded")] [Default("\"registered\"")] public string State { get; set; } = "registered";
    public long? ActivePolicyVersion { get; set; }
    public string? IdentityTenantId { get; set; }
    [Column(Flexible = true)] public JsonElement? Capabilities { get; set; }
    [Column(Flexible = true)] public JsonElement? Switches { get; set; }
    [Inside("closed", "open", "half_open")] [Default("\"closed\"")] public string Circuit { get; set; } = "closed";
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset UpdatedAt { get; set; }
}
