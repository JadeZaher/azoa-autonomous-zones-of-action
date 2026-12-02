using System.Text.Json.Serialization;
using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("tenant_member_link", Aggregate = "TenantMemberLink", Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("Links a tenant's external subject to an EXISTING node user (member handoff, link branch). One live link per subject and one per user, per tenant. Two phases: approval writes a PENDING row (confirmed_at none, retire_key = own id, so it holds no unique slot and resolves nowhere); the tenant's confirm with the one-time code makes it live (retire_key empty, confirmed_at set). Retired rows take their own id as retire_key again, so the two UNIQUE indexes bind live rows only and history is kept. See Services/Auth/AGENTS.md §member-link.")]
[Slice("identity")]
[Index("tenant_member_link_subject", Fields = new[] { "tenant_id", "external_subject", "retire_key" }, Unique = true)]
[Index("tenant_member_link_user", Fields = new[] { "tenant_id", "user_id", "retire_key" }, Unique = true)]
public sealed partial class TenantMemberLink : ISurrealRecord
{
    public const string SchemaNameConst = "tenant_member_link";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("tenant_id")] public string TenantId { get; set; } = string.Empty;
    [JsonPropertyName("external_subject")] public string ExternalSubject { get; set; } = string.Empty;
    [JsonPropertyName("user_id")] public string UserId { get; set; } = string.Empty;
    [JsonPropertyName("retired_child_user_id")] public string? RetiredChildUserId { get; set; }
    [JsonPropertyName("created_by_handoff_id")] public string CreatedByHandoffId { get; set; } = string.Empty;
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("retired_at")] public DateTimeOffset? RetiredAt { get; set; }
    [JsonPropertyName("retire_key")] [Default("\"\"")] public string RetireKey { get; set; } = string.Empty;
    [JsonPropertyName("confirmed_at")] public DateTimeOffset? ConfirmedAt { get; set; }
    [JsonPropertyName("code_digest")] [Default("\"\"")] public string CodeDigest { get; set; } = string.Empty;
    [JsonPropertyName("code_expires_at")] public DateTimeOffset? CodeExpiresAt { get; set; }
    [JsonPropertyName("failed_confirms")] [Default("0")] public long FailedConfirms { get; set; }
    [JsonPropertyName("approval_authority_json")] public string? ApprovalAuthorityJson { get; set; }
    [JsonPropertyName("child_retired_by_link")] [Default("false")] public bool ChildRetiredByLink { get; set; }
}
