-- ============================================================
-- Table: member_approval
-- Aggregate: MemberApproval (one parked member step of a delegated run, bound to its frozen input hash)
-- Guardrail: G6 SCHEMAFULL
-- Note: Id = first 32 hex of SHA-256(run|node|frozen input hash). Created when the step parks (the request row), then decided once by CAS: approved, rejected, expired or preauthorised. It is the audit of every member decision.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $member_approval_tier VALUE ["session", "device"];
DEFINE PARAM IF NOT EXISTS $member_approval_status VALUE ["pending", "approved", "rejected", "expired", "preauthorised"];

DEFINE TABLE IF NOT EXISTS member_approval SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS run_id ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS node_id ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS execution_id ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS step_kind ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS action_id ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS published_version_hash ON TABLE member_approval TYPE string;
DEFINE FIELD IF NOT EXISTS frozen_input_hash ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS grant_id ON TABLE member_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS tier ON TABLE member_approval TYPE string
    ASSERT $value INSIDE $member_approval_tier;
DEFINE FIELD IF NOT EXISTS status ON TABLE member_approval TYPE string
    ASSERT $value INSIDE $member_approval_status;
DEFINE FIELD IF NOT EXISTS device_approval_id ON TABLE member_approval TYPE option<string>;
DEFINE FIELD IF NOT EXISTS digest ON TABLE member_approval TYPE option<string>;
DEFINE FIELD IF NOT EXISTS decided_by ON TABLE member_approval TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE member_approval TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE member_approval TYPE datetime;
DEFINE FIELD IF NOT EXISTS decided_at ON TABLE member_approval TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS member_approval_user_status
    ON TABLE member_approval
    FIELDS user_id, status;

DEFINE INDEX IF NOT EXISTS member_approval_run
    ON TABLE member_approval
    FIELDS run_id;
