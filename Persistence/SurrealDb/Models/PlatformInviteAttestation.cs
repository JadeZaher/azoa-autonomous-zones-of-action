// SPDX-License-Identifier: UNLICENSED

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("platform_invite_attestation",
    Aggregate = "PlatformInviteAttestation (Persistence/SurrealDb/Models/PlatformInviteAttestation.cs)",
    Guardrail = "G6 SCHEMAFULL; invite-granted identity verification")]
[SurrealNote("One row per user: identity verification granted by a verified dapp-builder invitation, attested by the inviting operator. Honoured by KycGateService in every posture, never over an AML hold or a vendor REJECTED verdict. Created in the account-creation transaction; revoke sets revoked_at. Grants and revokes are chained in node_admin_audit. See Services/PlatformInvitations/AGENTS.md.")]
[Slice("identity")]
public partial class PlatformInviteAttestation : ISurrealRecord
{
    public const string SchemaNameConst = "platform_invite_attestation";
    public string SchemaName => SchemaNameConst;

    /// <summary>The user id, Guid N.</summary>
    [Id, Column(Order = 1)]
    [Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Column(Order = 2)]
    [Required(NotEmpty = true)]
    public string InvitationId { get; set; } = string.Empty;

    /// <summary>The inviting operator actor (the attester).</summary>
    [Column(Order = 3)]
    [Required(NotEmpty = true)]
    public string AttestedBy { get; set; } = string.Empty;

    [Column(Order = 4)]
    public DateTimeOffset AttestedAt { get; set; }

    [Column(Order = 5)]
    public DateTimeOffset? RevokedAt { get; set; }

    [Column(Order = 6)]
    public string? RevokedBy { get; set; }

    /// <summary>False for an unverified, email-bound invitation (the row only carries the withheld role).</summary>
    [Column(Order = 7)]
    public bool GrantsVerification { get; set; } = true;

    /// <summary>Email-bound invitation: role and verification wait for the AZOA mailbox proof of the bound address.</summary>
    [Column(Order = 8)]
    public bool AwaitingEmailProof { get; set; }
}
