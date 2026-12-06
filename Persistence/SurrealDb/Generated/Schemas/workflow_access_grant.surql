-- ============================================================
-- Table: workflow_access_grant
-- Aggregate: WorkflowAccessGrant (who may run a published workflow besides its owner)
-- Guardrail: G6 SCHEMAFULL
-- Note: Id = first 32 hex of SHA-256(action|subject). subject = any-member or member:<id>. A row overrides the legacy run_access/invited_user_ids fields for its subject; revoked_at ends it. Grandfathered rows come from Migrations/20261205_120000 (D1).
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $workflow_access_grant_permission VALUE ["workflow.run"];
DEFINE PARAM IF NOT EXISTS $workflow_access_grant_source VALUE ["grandfathered", "invite", "owner"];

DEFINE TABLE IF NOT EXISTS workflow_access_grant SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE workflow_access_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS action_id ON TABLE workflow_access_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS subject ON TABLE workflow_access_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS permission ON TABLE workflow_access_grant TYPE string
    ASSERT $value INSIDE $workflow_access_grant_permission;
DEFINE FIELD IF NOT EXISTS source ON TABLE workflow_access_grant TYPE string
    ASSERT $value INSIDE $workflow_access_grant_source;
DEFINE FIELD IF NOT EXISTS granted_by ON TABLE workflow_access_grant TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS granted_at ON TABLE workflow_access_grant TYPE datetime;
DEFINE FIELD IF NOT EXISTS revoked_at ON TABLE workflow_access_grant TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS revoked_by ON TABLE workflow_access_grant TYPE option<string>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS workflow_access_grant_action
    ON TABLE workflow_access_grant
    FIELDS action_id;
