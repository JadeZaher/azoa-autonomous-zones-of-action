// SPDX-License-Identifier: UNLICENSED

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Persistence.SurrealDb.Models;

[SurrealTable("developer_access_request",
    Aggregate = "Member request for developer access (API keys)",
    Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("One row per member, keyed by the user id, so a member can never hold two open requests. A decline keeps the row; a later request after the cooldown overwrites it under a version check. History lives in developer_access_audit. See Services/DeveloperAccess/AGENTS.md.")]
[Slice("identity")]
public sealed partial class DeveloperAccessRequest : ISurrealRecord
{
    public const string SchemaNameConst = "developer_access_request";
    public string SchemaName => SchemaNameConst;

    /// <summary>Record key: the requesting user id, N-format.</summary>
    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    /// <summary>What the member said they are building (1-500 characters).</summary>
    [Required(NotEmpty = true)]
    public string Purpose { get; set; } = string.Empty;

    [Inside("pending", "approved", "declined")]
    public string Status { get; set; } = "pending";

    public DateTimeOffset RequestedAt { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    /// <summary>Real operator actor, or <c>auto:test-posture</c> when auto-approved.</summary>
    public string? DecidedBy { get; set; }

    public string? DecisionReason { get; set; }

    public long Version { get; set; }
}
