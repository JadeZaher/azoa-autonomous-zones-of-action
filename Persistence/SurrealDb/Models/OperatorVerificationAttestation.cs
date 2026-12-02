// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("operator_verification_attestation",
    Aggregate = "Operator-attested KYC/KYB verification",
    Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("One row per (kind, subject): the current testing-only operator attestation. Vendor KYC/KYB rows are never touched; withdrawal sets withdrawn_at and keeps the row. History lives in operator_verification_attestation_audit. See Services/OperatorAttestation/AGENTS.md.")]
[Slice("identity")]
public sealed partial class OperatorVerificationAttestation : ISurrealRecord
{
    public const string SchemaNameConst = "operator_verification_attestation";
    public string SchemaName => SchemaNameConst;

    /// <summary>Record key <c>{kind}_{subject N-format guid}</c>.</summary>
    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Inside("kyc", "kyb")]
    public string Kind { get; set; } = "kyc";

    /// <summary>User id (kyc) or tenant id (kyb), N-format.</summary>
    [Required(NotEmpty = true)]
    public string SubjectId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string Reason { get; set; } = string.Empty;

    /// <summary>Real operator actor: <c>legacy-operator</c> | <c>admin:&lt;id&gt;</c> | <c>root:&lt;fingerprint&gt;</c>.</summary>
    [Required(NotEmpty = true)]
    public string AttestedBy { get; set; } = string.Empty;

    public DateTimeOffset AttestedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Posture label at attestation time (<c>simulated</c> | <c>test-network</c>).</summary>
    [Required(NotEmpty = true)]
    public string Posture { get; set; } = string.Empty;

    public DateTimeOffset? WithdrawnAt { get; set; }

    public string? WithdrawnBy { get; set; }

    public string? WithdrawnReason { get; set; }

    public long Version { get; set; }
}
