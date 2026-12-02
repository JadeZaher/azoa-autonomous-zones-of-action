// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("devkit_pairing",
    Aggregate = "Short-lived DevKit login pairing",
    Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("One row per pairing started by a developer tool. Holds only hashes of the typed code and the PKCE challenge; the API key is minted at redeem time and never stored here. See Services/DevKit/AGENTS.md.")]
[Slice("identity")]
[Index("devkit_pairing_user_code", Fields = new[] { "user_code_hash" }, Unique = true)]
public sealed partial class DevkitPairing : ISurrealRecord
{
    public const string SchemaNameConst = "devkit_pairing";
    public string SchemaName => SchemaNameConst;

    /// <summary>Record key and public pairing id: 32 random lowercase hex characters.</summary>
    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string ClientName { get; set; } = string.Empty;

    [Inside("author")]
    public string Preset { get; set; } = "author";

    /// <summary>SHA-256 hex of the normalized user code.</summary>
    [Required(NotEmpty = true)]
    public string UserCodeHash { get; set; } = string.Empty;

    /// <summary>SHA-256 hex of the S256 challenge string.</summary>
    [Required(NotEmpty = true)]
    public string ChallengeHash { get; set; } = string.Empty;

    [Inside("pending", "approved", "denied", "redeemed")]
    public string Status { get; set; } = "pending";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Coarse requester hint (masked address and short client string) shown on the approval screen.</summary>
    public string? RequesterHint { get; set; }

    /// <summary>The member who decided, N-format.</summary>
    public string? DecidedBy { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    public DateTimeOffset? LastPolledAt { get; set; }

    public DateTimeOffset? RedeemedAt { get; set; }
}
