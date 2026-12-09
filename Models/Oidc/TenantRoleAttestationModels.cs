// SPDX-License-Identifier: UNLICENSED

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Models.Oidc;

[SurrealTable("tenant_role_attestation",
    Aggregate = "TenantRoleAttestation (non-financial ecosystem governance role badge)",
    Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("Non-financial Tier 1 role/badge attestation issued by a tenant for an opted-in OIDC member or live consent grantor; carries zero value authority and never triggers IRealValueKycGate. Record id = SHA-256(role-attestation-v1|tenant_id|user_id|scope|role).")]
[Slice("identity")]
[Index("tenant_role_attestation_tenant_user", Fields = new[] { "tenant_id", "user_id", "status" })]
[Index("tenant_role_attestation_user", Fields = new[] { "user_id", "status" })]
public partial class TenantRoleAttestation : ISurrealRecord
{
    public const string SchemaNameConst = "tenant_role_attestation";
    public string SchemaName => SchemaNameConst;

    [Id]
    [Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string TenantId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string UserId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string Scope { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string Role { get; set; } = string.Empty;

    public string? SourceRef { get; set; }

    public string? RevokeReason { get; set; }

    [Inside("active", "revoked")]
    public string Status { get; set; } = "active";

    public DateTimeOffset IssuedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    [Default("0")]
    public long StateVersion { get; set; }
}

/// <summary>Request body for <c>POST /api/tenant/role-attestations</c> (non-financial Tier 1 role badge).</summary>
public sealed class IssueRoleAttestationRequest
{
    /// <summary>Target AZOA user id when known to the tenant (<c>azoa_id</c> shared).</summary>
    public Guid? RecipientUserId { get; set; }

    /// <summary>Optional OIDC client id paired with <see cref="Sub"/> when addressing a pairwise-only OIDC member.</summary>
    public string? ClientId { get; set; }

    /// <summary>Optional pairwise OIDC subject paired with <see cref="ClientId"/>.</summary>
    public string? Sub { get; set; }

    /// <summary>Ecosystem/circle/domain scope (defaults to <c>ecosystem</c> when blank).</summary>
    public string? Scope { get; set; }

    /// <summary>Non-financial role or governance badge identifier (e.g. <c>steward</c>, <c>lead_link</c>).</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>Optional external governance record reference (e.g. NEOS decision record or agreement id).</summary>
    public string? SourceRef { get; set; }
}

/// <summary>Optional body for <c>POST /api/tenant/role-attestations/{attestationId}/revoke</c>.</summary>
public sealed class RevokeRoleAttestationRequest
{
    public string? Reason { get; set; }
}

/// <summary>Allowlist projection of a non-financial tenant role attestation.</summary>
public sealed record TenantRoleAttestationResponse(
    string AttestationId,
    Guid TenantId,
    Guid RecipientUserId,
    string Scope,
    string Role,
    string? SourceRef,
    string Status,
    DateTimeOffset IssuedAt,
    DateTimeOffset? RevokedAt,
    string? RevokeReason);
