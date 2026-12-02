-- ============================================================
-- Table: tenant_member_link_audit
-- Aggregate: TenantMemberLinkAudit
-- Guardrail: G6 SCHEMAFULL
-- Note: Append-only record of member link decisions: pending approval, created (confirmed), refused (reason code), declined, retired and failed sign-ins (which also feed the per-handoff attempt cap). Holds ids and codes only, never credentials. See Services/Auth/AGENTS.md §member-link.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $tenant_member_link_audit_action VALUE ["pending", "created", "refused", "declined", "retired", "sign_in_failed"];

DEFINE TABLE IF NOT EXISTS tenant_member_link_audit SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE tenant_member_link_audit TYPE string;
DEFINE FIELD IF NOT EXISTS action ON TABLE tenant_member_link_audit TYPE string
    ASSERT $value INSIDE $tenant_member_link_audit_action;
DEFINE FIELD IF NOT EXISTS tenant_id ON TABLE tenant_member_link_audit TYPE string;
DEFINE FIELD IF NOT EXISTS external_subject ON TABLE tenant_member_link_audit TYPE string;
DEFINE FIELD IF NOT EXISTS user_id ON TABLE tenant_member_link_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS actor ON TABLE tenant_member_link_audit TYPE string;
DEFINE FIELD IF NOT EXISTS handoff_id ON TABLE tenant_member_link_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS reason_code ON TABLE tenant_member_link_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS occurred_at ON TABLE tenant_member_link_audit TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS tenant_member_link_audit_handoff
    ON TABLE tenant_member_link_audit
    FIELDS handoff_id, action;

DEFINE INDEX IF NOT EXISTS tenant_member_link_audit_tenant
    ON TABLE tenant_member_link_audit
    FIELDS tenant_id, occurred_at;
