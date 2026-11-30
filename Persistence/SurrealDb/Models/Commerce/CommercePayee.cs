// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_payee", Aggregate = "Payee per (binding, subject, kind) (spec 7.3, 7.3b)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("A partner-created payee starts invited and is paid only after the seller accepts in their own session.")]
[Slice("commerce")]
[Index("commerce_payee_binding_subject_kind", Fields = new[] { "binding_id", "subject", "kind" }, Unique = true)]
[Index("commerce_payee_account_kind", Fields = new[] { "sub_product_id", "environment", "kind", "connected_account_id" }, Unique = true)]
public sealed partial class CommercePayee : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_payee";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [References(typeof(CommerceCredentialBinding), Optional = false)] public string BindingId { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string Subject { get; set; } = string.Empty;
    [Inside("seller", "partner", "affiliate")] public string Kind { get; set; } = string.Empty;
    [References(typeof(CommerceConnectedAccount), Optional = true)] public string? ConnectedAccountId { get; set; }
    [Inside("invited", "active", "held", "suspended", "offboarded")] [Default("\"invited\"")] public string Status { get; set; } = "invited";
    public DateTimeOffset? AcceptedAt { get; set; }
    [Default("0")] public long Version { get; set; } = 0;
    public DateTimeOffset CreatedAt { get; set; }
}
