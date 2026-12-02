// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("operator_verification_attestation_audit",
    Aggregate = "Application-append-only operator attestation audit",
    Guardrail = "The store exposes create-only evidence of every attest, withdraw and refused attempt")]
[Slice("identity")]
[Index("operator_attestation_audit_subject", Fields = new[] { "kind", "subject_id", "occurred_at" })]
public sealed partial class OperatorVerificationAttestationAudit : ISurrealRecord
{
    public const string SchemaNameConst = "operator_verification_attestation_audit";
    public string SchemaName => SchemaNameConst;

    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Inside("attest", "withdraw")]
    public string Action { get; set; } = "attest";

    [Inside("ok", "refused")]
    public string Outcome { get; set; } = "ok";

    /// <summary>Stable refusal code when <see cref="Outcome"/> is refused.</summary>
    public string? RefusalCode { get; set; }

    [Inside("kyc", "kyb")]
    public string Kind { get; set; } = "kyc";

    [Required(NotEmpty = true)]
    public string SubjectId { get; set; } = string.Empty;

    /// <summary>Real operator actor: <c>legacy-operator</c> | <c>admin:&lt;id&gt;</c> | <c>root:&lt;fingerprint&gt;</c>.</summary>
    [Required(NotEmpty = true)]
    public string Actor { get; set; } = string.Empty;

    public string? Reason { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Node posture when the action ran: <c>simulated</c>, <c>test-network</c>, or <c>real-value:&lt;armed reasons&gt;</c>.</summary>
    [Required(NotEmpty = true)]
    public string Posture { get; set; } = string.Empty;

    [Default("time::now()"), ReadOnly]
    public DateTimeOffset OccurredAt { get; set; }
}
