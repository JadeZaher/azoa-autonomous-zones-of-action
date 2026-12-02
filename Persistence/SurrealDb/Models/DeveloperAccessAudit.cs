// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("developer_access_audit",
    Aggregate = "Application-append-only developer access audit",
    Guardrail = "The store exposes create-only evidence of every request, decision and refused attempt")]
[Slice("identity")]
[Index("developer_access_audit_user", Fields = new[] { "user_id", "occurred_at" })]
public sealed partial class DeveloperAccessAudit : ISurrealRecord
{
    public const string SchemaNameConst = "developer_access_audit";
    public string SchemaName => SchemaNameConst;

    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Inside("request", "approve", "decline")]
    public string Action { get; set; } = "request";

    [Inside("ok", "refused")]
    public string Outcome { get; set; } = "ok";

    /// <summary>Stable refusal code when <see cref="Outcome"/> is refused.</summary>
    public string? RefusalCode { get; set; }

    /// <summary>The member the request belongs to, N-format.</summary>
    [Required(NotEmpty = true)]
    public string UserId { get; set; } = string.Empty;

    /// <summary>The member, an operator actor (<c>legacy-operator</c> | <c>admin:&lt;id&gt;</c> | <c>root:&lt;fingerprint&gt;</c>) or <c>auto:test-posture</c>.</summary>
    [Required(NotEmpty = true)]
    public string Actor { get; set; } = string.Empty;

    public string? Detail { get; set; }

    [Default("time::now()"), ReadOnly]
    public DateTimeOffset OccurredAt { get; set; }
}
