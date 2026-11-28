-- ============================================================
-- Table: tenant_profile
-- Aggregate: TenantProfile (public tenant card)
-- Guardrail: G6 SCHEMAFULL
-- Note: 1:1 with the tenant user; id = tenant user id N.
-- ============================================================

DEFINE TABLE IF NOT EXISTS tenant_profile SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE tenant_profile TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS display_name ON TABLE tenant_profile TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS verified_domain ON TABLE tenant_profile TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE tenant_profile TYPE datetime;
