-- ============================================================
-- Table: tenant_member_link
-- Aggregate: TenantMemberLink
-- Guardrail: G6 SCHEMAFULL
-- Note: Links a tenant's external subject to an EXISTING node user (member handoff, link branch). One live link per subject and one per user, per tenant. Two phases: approval writes a PENDING row (confirmed_at none, retire_key = own id, so it holds no unique slot and resolves nowhere); the tenant's confirm with the one-time code makes it live (retire_key empty, confirmed_at set). Retired rows take their own id as retire_key again, so the two UNIQUE indexes bind live rows only and history is kept. See Services/Auth/AGENTS.md §member-link.
-- ============================================================

DEFINE TABLE IF NOT EXISTS tenant_member_link SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE tenant_member_link TYPE string;
DEFINE FIELD IF NOT EXISTS tenant_id ON TABLE tenant_member_link TYPE string;
DEFINE FIELD IF NOT EXISTS external_subject ON TABLE tenant_member_link TYPE string;
DEFINE FIELD IF NOT EXISTS user_id ON TABLE tenant_member_link TYPE string;
DEFINE FIELD IF NOT EXISTS retired_child_user_id ON TABLE tenant_member_link TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_by_handoff_id ON TABLE tenant_member_link TYPE string;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE tenant_member_link TYPE datetime;
DEFINE FIELD IF NOT EXISTS retired_at ON TABLE tenant_member_link TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS retire_key ON TABLE tenant_member_link TYPE string
    DEFAULT "";
DEFINE FIELD IF NOT EXISTS confirmed_at ON TABLE tenant_member_link TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS code_digest ON TABLE tenant_member_link TYPE string
    DEFAULT "";
DEFINE FIELD IF NOT EXISTS code_expires_at ON TABLE tenant_member_link TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS failed_confirms ON TABLE tenant_member_link TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS approval_authority_json ON TABLE tenant_member_link TYPE option<string>;
DEFINE FIELD IF NOT EXISTS child_retired_by_link ON TABLE tenant_member_link TYPE bool
    DEFAULT false;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS tenant_member_link_subject
    ON TABLE tenant_member_link
    FIELDS tenant_id, external_subject, retire_key
    UNIQUE;

DEFINE INDEX IF NOT EXISTS tenant_member_link_user
    ON TABLE tenant_member_link
    FIELDS tenant_id, user_id, retire_key
    UNIQUE;
