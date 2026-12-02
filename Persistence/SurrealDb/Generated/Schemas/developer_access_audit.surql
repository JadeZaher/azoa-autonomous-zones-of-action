-- ============================================================
-- Table: developer_access_audit
-- Aggregate: Application-append-only developer access audit
-- Guardrail: The store exposes create-only evidence of every request, decision and refused attempt
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $developer_access_audit_action VALUE ["request", "approve", "decline"];
DEFINE PARAM IF NOT EXISTS $developer_access_audit_outcome VALUE ["ok", "refused"];

DEFINE TABLE IF NOT EXISTS developer_access_audit SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE developer_access_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS action ON TABLE developer_access_audit TYPE string
    ASSERT $value INSIDE $developer_access_audit_action;
DEFINE FIELD IF NOT EXISTS outcome ON TABLE developer_access_audit TYPE string
    ASSERT $value INSIDE $developer_access_audit_outcome;
DEFINE FIELD IF NOT EXISTS refusal_code ON TABLE developer_access_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS user_id ON TABLE developer_access_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS actor ON TABLE developer_access_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS detail ON TABLE developer_access_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS occurred_at ON TABLE developer_access_audit TYPE datetime
    DEFAULT time::now()
    READONLY;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS developer_access_audit_user
    ON TABLE developer_access_audit
    FIELDS user_id, occurred_at;
