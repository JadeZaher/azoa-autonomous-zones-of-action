-- ============================================================
-- Table: tenant_role_attestation
-- Aggregate: TenantRoleAttestation (non-financial ecosystem governance role badge)
-- Guardrail: G6 SCHEMAFULL
-- Note: Non-financial Tier 1 role/badge attestation issued by a tenant for an opted-in OIDC member or live consent grantor; carries zero value authority and never triggers IRealValueKycGate. Record id = SHA-256(role-attestation-v1|tenant_id|user_id|scope|role).
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $tenant_role_attestation_status VALUE ["active", "revoked"];

DEFINE TABLE IF NOT EXISTS tenant_role_attestation SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE tenant_role_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS tenant_id ON TABLE tenant_role_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE tenant_role_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS scope ON TABLE tenant_role_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS role ON TABLE tenant_role_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS source_ref ON TABLE tenant_role_attestation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS revoke_reason ON TABLE tenant_role_attestation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS status ON TABLE tenant_role_attestation TYPE string
    ASSERT $value INSIDE $tenant_role_attestation_status;
DEFINE FIELD IF NOT EXISTS issued_at ON TABLE tenant_role_attestation TYPE datetime;
DEFINE FIELD IF NOT EXISTS revoked_at ON TABLE tenant_role_attestation TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS state_version ON TABLE tenant_role_attestation TYPE int
    DEFAULT 0;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS tenant_role_attestation_tenant_user
    ON TABLE tenant_role_attestation
    FIELDS tenant_id, user_id, status;

DEFINE INDEX IF NOT EXISTS tenant_role_attestation_user
    ON TABLE tenant_role_attestation
    FIELDS user_id, status;
