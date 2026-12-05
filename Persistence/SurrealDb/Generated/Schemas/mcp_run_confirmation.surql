-- ============================================================
-- Table: mcp_run_confirmation
-- Aggregate: McpRunConfirmation (member's one-time yes to run another publisher's workflow version)
-- Guardrail: G6 SCHEMAFULL
-- Note: Record id = SHA-256(member|workflow|published version hash): a confirmation authorises exactly that version, never a later one.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $mcp_run_confirmation_status VALUE ["pending", "confirmed", "declined"];

DEFINE TABLE IF NOT EXISTS mcp_run_confirmation SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE mcp_run_confirmation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE mcp_run_confirmation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS action_id ON TABLE mcp_run_confirmation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS published_version_hash ON TABLE mcp_run_confirmation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS action_name ON TABLE mcp_run_confirmation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS publisher_id ON TABLE mcp_run_confirmation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS grant_id ON TABLE mcp_run_confirmation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS status ON TABLE mcp_run_confirmation TYPE string
    ASSERT $value INSIDE $mcp_run_confirmation_status;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE mcp_run_confirmation TYPE datetime;
DEFINE FIELD IF NOT EXISTS decided_at ON TABLE mcp_run_confirmation TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS mcp_run_confirmation_user
    ON TABLE mcp_run_confirmation
    FIELDS user_id;
