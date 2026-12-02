-- ============================================================
-- Table: developer_access_request
-- Aggregate: Member request for developer access (API keys)
-- Guardrail: G6 SCHEMAFULL
-- Note: One row per member, keyed by the user id, so a member can never hold two open requests. A decline keeps the row; a later request after the cooldown overwrites it under a version check. History lives in developer_access_audit. See Services/DeveloperAccess/AGENTS.md.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $developer_access_request_status VALUE ["pending", "approved", "declined"];

DEFINE TABLE IF NOT EXISTS developer_access_request SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE developer_access_request TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS purpose ON TABLE developer_access_request TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS status ON TABLE developer_access_request TYPE string
    ASSERT $value INSIDE $developer_access_request_status;
DEFINE FIELD IF NOT EXISTS requested_at ON TABLE developer_access_request TYPE datetime;
DEFINE FIELD IF NOT EXISTS decided_at ON TABLE developer_access_request TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS decided_by ON TABLE developer_access_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS decision_reason ON TABLE developer_access_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE developer_access_request TYPE int;
