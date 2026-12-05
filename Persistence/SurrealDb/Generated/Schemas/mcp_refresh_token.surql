-- ============================================================
-- Table: mcp_refresh_token
-- Aggregate: McpRefreshToken (single-use rotating refresh token)
-- Guardrail: G6 SCHEMAFULL
-- Note: Record id is the hex SHA-256 of the token; the token is never stored. consumed_at is the single-use CAS; a second use revokes the grant.
-- ============================================================

DEFINE TABLE IF NOT EXISTS mcp_refresh_token SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE mcp_refresh_token TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS grant_id ON TABLE mcp_refresh_token TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS created_at ON TABLE mcp_refresh_token TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE mcp_refresh_token TYPE datetime;
DEFINE FIELD IF NOT EXISTS consumed_at ON TABLE mcp_refresh_token TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS mcp_refresh_token_grant
    ON TABLE mcp_refresh_token
    FIELDS grant_id;
