// SPDX-License-Identifier: UNLICENSED

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("platform_invitation",
    Aggregate = "PlatformInvitation (Persistence/SurrealDb/Models/PlatformInvitation.cs)",
    Guardrail = "G6 SCHEMAFULL; single-use operator invitation")]
[SurrealNote("Operator-issued onboarding invitation (dapp-builder or node-admin). Only the v1 digest of the 256-bit token is stored. pending -> accepted is a CAS committed in the same transaction as the account it creates; pending|accepted -> revoked never deletes the account. Expiry is read-time. See Services/PlatformInvitations/AGENTS.md.")]
[Slice("identity")]
[Index("platform_invitation_token_hash", Fields = new[] { "token_hash" }, Unique = true)]
[Index("platform_invitation_status", Fields = new[] { "status" })]
public partial class PlatformInvitation : ISurrealRecord
{
    public const string SchemaNameConst = "platform_invitation";
    public string SchemaName => SchemaNameConst;

    public const string StatusPending = "pending";
    public const string StatusAccepted = "accepted";
    public const string StatusRevoked = "revoked";

    /// <summary>Guid N; the wire id is the D form.</summary>
    [Id, Column(Order = 1)]
    [Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Column(Order = 2)]
    [Inside("dapp-builder", "node-admin")]
    public string Kind { get; set; } = "dapp-builder";

    [Column(Order = 3)]
    [Required(NotEmpty = true)]
    public string TokenHash { get; set; } = string.Empty;

    /// <summary>Trimmed, lower-invariant; when set, the account must use exactly this address.</summary>
    [Column(Order = 4)]
    public string? Email { get; set; }

    [Column(Order = 5)]
    public string? DisplayName { get; set; }

    /// <summary>Built-in node-admin role id (node-admin kind only).</summary>
    [Column(Order = 6)]
    public string? NodeAdminRole { get; set; }

    /// <summary>dapp-builder: the invitee is verified by an invite attestation on acceptance.</summary>
    [Column(Order = 7)]
    public bool Verified { get; set; }

    [Column(Order = 8)]
    public string? Note { get; set; }

    [Column(Order = 9)]
    [Inside("pending", "accepted", "revoked")]
    public string Status { get; set; } = StatusPending;

    /// <summary>Operator actor that issued it: <c>legacy-operator</c> | <c>admin:&lt;id&gt;</c>.</summary>
    [Column(Order = 10)]
    [Required(NotEmpty = true)]
    public string CreatedBy { get; set; } = string.Empty;

    [Column(Order = 11)]
    public DateTimeOffset CreatedAt { get; set; }

    [Column(Order = 12)]
    public DateTimeOffset ExpiresAt { get; set; }

    [Column(Order = 13)]
    public DateTimeOffset? AcceptedAt { get; set; }

    /// <summary>Accepting user id (dapp-builder, Guid N) or node-admin record id (node-admin, Guid N).</summary>
    [Column(Order = 14)]
    public string? AcceptedByUserId { get; set; }

    [Column(Order = 15)]
    public DateTimeOffset? RevokedAt { get; set; }

    [Column(Order = 16)]
    public string? RevokedBy { get; set; }
}
