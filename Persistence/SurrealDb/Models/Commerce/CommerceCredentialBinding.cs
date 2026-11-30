// SPDX-License-Identifier: UNLICENSED
// Commerce persistence POCO; see Models/Commerce/AGENTS.md.

using System.Text.Json;
using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

[SurrealTable("commerce_credential_binding", Aggregate = "Credential binding (spec 8.0)", Guardrail = "G6 SCHEMAFULL; additive, no unit-rail reference")]
[SurrealNote("One binding per (sub_product, environment, mode); active_claim and own_keys_account_claim are DB-computed so the unique indexes hold whatever the writer sends.")]
[Slice("commerce")]
[Index("commerce_binding_active", Fields = new[] { "active_claim" }, Unique = true)]
[Index("commerce_binding_own_keys_account", Fields = new[] { "own_keys_account_claim" }, Unique = true)]
[Index("commerce_binding_scope", Fields = new[] { "sub_product_id", "environment", "state" })]
public sealed partial class CommerceCredentialBinding : ISurrealRecord
{
    public const string SchemaNameConst = "commerce_credential_binding";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string SubProductId { get; set; } = string.Empty;
    [Inside("test", "live")] public string Environment { get; set; } = string.Empty;
    [Inside("broker", "own_keys")] public string Mode { get; set; } = string.Empty;
    [Required(NotEmpty = true)] public string StripeAccountId { get; set; } = string.Empty;
    [Inside("pending_verification", "active", "draining", "retiring", "revoked")] [Default("\"pending_verification\"")] public string State { get; set; } = "pending_verification";
    [Column(Flexible = true)] public JsonElement? KeyRefs { get; set; }
    [Column(Flexible = true)] public JsonElement? EndpointIds { get; set; }
    [Default("false")] public bool Compromised { get; set; } = false;
    [Default("0")] public long Version { get; set; } = 0;
    public string? PrevHash { get; set; }
    [Required(NotEmpty = true)] public string Hash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    [Value("IF $this.state = \"active\" THEN string::concat($this.sub_product_id, \"|\", $this.environment) ELSE NONE END")] public string? ActiveClaim { get; set; }
    [Value("IF $this.mode = \"own_keys\" AND $this.state != \"revoked\" THEN string::concat($this.environment, \"|\", $this.stripe_account_id) ELSE NONE END")] public string? OwnKeysAccountClaim { get; set; }
}
