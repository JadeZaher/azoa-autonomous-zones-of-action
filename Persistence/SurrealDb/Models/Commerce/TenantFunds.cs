// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("tenant_funds", Aggregate = "Last lock in the I10 order (spec 9)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("Sends and refunds CAS the version here.")]
[Slice("commerce")]
[Index("tenant_funds_scope", Fields = new[] { "sub_product_id", "environment", "binding_id" }, Unique = true)]
public sealed partial class TenantFunds : ISurrealRecord
{
    public const string SchemaNameConst = "tenant_funds";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset UpdatedAt { get; set; }
}
