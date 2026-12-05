// SPDX-License-Identifier: UNLICENSED
// Hand-authored SurrealDB POCOs for the public MCP connector; see Services/McpConnector/AGENTS.md.

#nullable enable

using SurrealForge.Client;
using SurrealForge.Client.Schema;

namespace AZOA.WebAPI.Models.Oidc;

[SurrealTable("mcp_grant", Aggregate = "McpGrant (one connector consent = one refresh-token family)", Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("Created when a member approves an MCP client. Every access and refresh token names it (fid); revoked_at ends them all. Record id is random.")]
[Slice("identity")]
[Index("mcp_grant_user", Fields = new[] { "user_id" })]
[Index("mcp_grant_code", Fields = new[] { "code_id" })]
public partial class McpGrant : ISurrealRecord
{
    public const string SchemaNameConst = "mcp_grant";
    public string SchemaName => SchemaNameConst;

    [Id]
    [Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    /// <summary>Member id, N format.</summary>
    [Required(NotEmpty = true)]
    public string UserId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string ClientId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string ClientName { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string ClientHost { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string Resource { get; set; } = string.Empty;

    /// <summary>Space-separated granted scopes.</summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary>Digest id of the authorization code that created the grant; a replay of that code revokes it.</summary>
    public string? CodeId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Absolute end of the family (refresh tokens never outlive it).</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    [Inside("member", "reuse", "watermark", "account", "code_reuse")]
    public string? RevokedReason { get; set; }
}

[SurrealTable("mcp_refresh_token", Aggregate = "McpRefreshToken (single-use rotating refresh token)", Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("Record id is the hex SHA-256 of the token; the token is never stored. consumed_at is the single-use CAS; a second use revokes the grant.")]
[Slice("identity")]
[Index("mcp_refresh_token_grant", Fields = new[] { "grant_id" })]
public partial class McpRefreshToken : ISurrealRecord
{
    public const string SchemaNameConst = "mcp_refresh_token";
    public string SchemaName => SchemaNameConst;

    [Id]
    [Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string GrantId { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Idle expiry: the earlier of the idle window and the grant's absolute end.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? ConsumedAt { get; set; }
}

[SurrealTable("mcp_tool_audit", Aggregate = "Application-append-only MCP write-tool audit", Guardrail = "The store exposes create-only evidence of every write tool call")]
[Slice("identity")]
[Index("mcp_tool_audit_user", Fields = new[] { "user_id", "occurred_at" })]
public sealed partial class McpToolAudit : ISurrealRecord
{
    public const string SchemaNameConst = "mcp_tool_audit";
    public string SchemaName => SchemaNameConst;

    [Id, Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    /// <summary>The acting member, N format.</summary>
    [Required(NotEmpty = true)]
    public string UserId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string ClientId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string GrantId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string Tool { get; set; } = string.Empty;

    /// <summary>Workflow or run id the call targeted, when known.</summary>
    public string? Target { get; set; }

    [Inside("ok", "refused", "failed")]
    public string Outcome { get; set; } = "ok";

    /// <summary>Who confirmed the write: <c>member</c> (elicitation) or <c>assistant</c> (agreed flag).</summary>
    public string? ConfirmedBy { get; set; }

    public string? Detail { get; set; }

    [Default("time::now()"), ReadOnly]
    public DateTimeOffset OccurredAt { get; set; }
}

[SurrealTable("mcp_run_confirmation", Aggregate = "McpRunConfirmation (member's one-time yes to run another publisher's workflow version)", Guardrail = "G6 SCHEMAFULL")]
[SurrealNote("Random id. Bound to member + workflow + published version hash + the grant that asked. once = one run, 15 min; standing = every run of that version by that grant, 30 days.")]
[Slice("identity")]
[Index("mcp_run_confirmation_user", Fields = new[] { "user_id" })]
[Index("mcp_run_confirmation_grant", Fields = new[] { "grant_id" })]
public partial class McpRunConfirmation : ISurrealRecord
{
    public const string SchemaNameConst = "mcp_run_confirmation";
    public string SchemaName => SchemaNameConst;

    [Id]
    [Required(NotEmpty = true)]
    public string Id { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string UserId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string ActionId { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string PublishedVersionHash { get; set; } = string.Empty;

    [Required(NotEmpty = true)]
    public string ActionName { get; set; } = string.Empty;

    /// <summary>Publisher member id, N format (shown to the member as the publisher's name).</summary>
    [Required(NotEmpty = true)]
    public string PublisherId { get; set; } = string.Empty;

    /// <summary>The grant (connection) that asked; only that grant may use the confirmation.</summary>
    [Required(NotEmpty = true)]
    public string GrantId { get; set; } = string.Empty;

    [Inside("once", "standing")]
    public string Kind { get; set; } = "once";

    /// <summary>Pending: when the request lapses. once: when the single run must have started. standing: end of the pre-authorisation.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    [Inside("pending", "confirmed", "declined", "used", "revoked")]
    public string Status { get; set; } = "pending";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
}
