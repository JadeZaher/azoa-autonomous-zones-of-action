-- ============================================================
-- Table: mcp_grant
-- Aggregate: McpGrant (one connector consent = one refresh-token family)
-- Guardrail: G6 SCHEMAFULL
-- Note: Created when a member approves an MCP client. Every access and refresh token names it (fid); revoked_at ends them all. Record id is random.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $mcp_grant_revoked_reason VALUE ["member", "reuse", "watermark", "account", "code_reuse"];

DEFINE TABLE IF NOT EXISTS mcp_grant SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE mcp_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE mcp_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_id ON TABLE mcp_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_name ON TABLE mcp_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_host ON TABLE mcp_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS resource ON TABLE mcp_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS scope ON TABLE mcp_grant TYPE string;
DEFINE FIELD IF NOT EXISTS code_id ON TABLE mcp_grant TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE mcp_grant TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE mcp_grant TYPE datetime;
DEFINE FIELD IF NOT EXISTS last_used_at ON TABLE mcp_grant TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS revoked_at ON TABLE mcp_grant TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS revoked_reason ON TABLE mcp_grant TYPE option<string>
    ASSERT $value INSIDE $mcp_grant_revoked_reason;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS mcp_grant_user
    ON TABLE mcp_grant
    FIELDS user_id;

DEFINE INDEX IF NOT EXISTS mcp_grant_code
    ON TABLE mcp_grant
    FIELDS code_id;
