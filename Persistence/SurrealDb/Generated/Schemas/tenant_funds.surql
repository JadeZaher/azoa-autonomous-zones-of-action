-- ============================================================
-- Table: tenant_funds
-- Aggregate: Last lock in the I10 order (spec 9)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Sends and refunds CAS the version here.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $tenant_funds_environment VALUE ["test", "live"];

DEFINE TABLE IF NOT EXISTS tenant_funds SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE tenant_funds TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE tenant_funds TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE tenant_funds TYPE string
    ASSERT $value INSIDE $tenant_funds_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE tenant_funds TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS version ON TABLE tenant_funds TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE tenant_funds TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS tenant_funds_scope
    ON TABLE tenant_funds
    FIELDS sub_product_id, environment, binding_id
    UNIQUE;
