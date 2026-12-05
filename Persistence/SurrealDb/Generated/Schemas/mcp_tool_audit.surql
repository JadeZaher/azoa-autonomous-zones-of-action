-- ============================================================
-- Table: mcp_tool_audit
-- Aggregate: Application-append-only MCP write-tool audit
-- Guardrail: The store exposes create-only evidence of every write tool call
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $mcp_tool_audit_outcome VALUE ["ok", "refused", "failed"];

DEFINE TABLE IF NOT EXISTS mcp_tool_audit SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE mcp_tool_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE mcp_tool_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_id ON TABLE mcp_tool_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS grant_id ON TABLE mcp_tool_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS tool ON TABLE mcp_tool_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS target ON TABLE mcp_tool_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS outcome ON TABLE mcp_tool_audit TYPE string
    ASSERT $value INSIDE $mcp_tool_audit_outcome;
DEFINE FIELD IF NOT EXISTS confirmed_by ON TABLE mcp_tool_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS detail ON TABLE mcp_tool_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS occurred_at ON TABLE mcp_tool_audit TYPE datetime
    DEFAULT time::now()
    READONLY;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS mcp_tool_audit_user
    ON TABLE mcp_tool_audit
    FIELDS user_id, occurred_at;
