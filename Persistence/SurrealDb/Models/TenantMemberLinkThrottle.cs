using System.Text.Json.Serialization;
using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("tenant_member_link_throttle", Aggregate = "TenantMemberLinkThrottle", Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("Compare-and-set attempt counters for link sign-in: one row per handoff and one per submitted-identifier digest. Holds keys and counts only. See Services/Auth/AGENTS.md section member-link.")]
[Slice("identity")]
public sealed partial class TenantMemberLinkThrottle : ISurrealRecord
{
    public const string SchemaNameConst = "tenant_member_link_throttle";
    public string SchemaName => SchemaNameConst;
    [Id] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("attempts")] public long Attempts { get; set; }
    [JsonPropertyName("window_started_at")] public DateTimeOffset WindowStartedAt { get; set; }
}
