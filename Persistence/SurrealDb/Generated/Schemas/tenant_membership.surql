-- ============================================================
-- Table: tenant_membership
-- Aggregate: TenantMembership (person joined a site)
-- Guardrail: G6 SCHEMAFULL
-- Note: Record id = SHA-256(tenant|user); unique (tenant_id, user_id). consent_grant is not replaced by membership.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $tenant_membership_status VALUE ["active", "left", "ended_by_site"];

DEFINE TABLE IF NOT EXISTS tenant_membership SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE tenant_membership TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS tenant_id ON TABLE tenant_membership TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE tenant_membership TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS status ON TABLE tenant_membership TYPE string
    ASSERT $value INSIDE $tenant_membership_status;
DEFINE FIELD IF NOT EXISTS share_azoa_id ON TABLE tenant_membership TYPE bool;
DEFINE FIELD IF NOT EXISTS roles ON TABLE tenant_membership TYPE array<string>;
DEFINE FIELD IF NOT EXISTS joined_at ON TABLE tenant_membership TYPE datetime;
DEFINE FIELD IF NOT EXISTS ended_at ON TABLE tenant_membership TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS tenant_membership_pair
    ON TABLE tenant_membership
    FIELDS tenant_id, user_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS tenant_membership_user
    ON TABLE tenant_membership
    FIELDS user_id;
