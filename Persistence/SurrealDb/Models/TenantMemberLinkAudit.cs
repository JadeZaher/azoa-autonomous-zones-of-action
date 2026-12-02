using System.Text.Json.Serialization;
using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("tenant_member_link_audit", Aggregate = "TenantMemberLinkAudit", Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("Append-only record of member link decisions: pending approval, created (confirmed), refused (reason code), declined, retired and failed sign-ins (which also feed the per-handoff attempt cap). Holds ids and codes only, never credentials. See Services/Auth/AGENTS.md §member-link.")]
[Slice("identity")]
[Index("tenant_member_link_audit_handoff", Fields = new[] { "handoff_id", "action" })]
[Index("tenant_member_link_audit_tenant", Fields = new[] { "tenant_id", "occurred_at" })]
public sealed partial class TenantMemberLinkAudit : ISurrealRecord
{
    public const string SchemaNameConst = "tenant_member_link_audit";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("action")] [Inside("pending", "created", "refused", "declined", "retired", "sign_in_failed")] public string Action { get; set; } = string.Empty;
    [JsonPropertyName("tenant_id")] public string TenantId { get; set; } = string.Empty;
    [JsonPropertyName("external_subject")] public string ExternalSubject { get; set; } = string.Empty;
    [JsonPropertyName("user_id")] public string? UserId { get; set; }
    [JsonPropertyName("actor")] public string Actor { get; set; } = string.Empty;
    [JsonPropertyName("handoff_id")] public string? HandoffId { get; set; }
    [JsonPropertyName("reason_code")] public string? ReasonCode { get; set; }
    [JsonPropertyName("occurred_at")] public DateTimeOffset OccurredAt { get; set; }
}
