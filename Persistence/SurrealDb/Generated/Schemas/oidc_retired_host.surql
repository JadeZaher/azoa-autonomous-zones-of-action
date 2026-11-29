-- ============================================================
-- Table: oidc_retired_host
-- Aggregate: OidcRetiredHost (never re-registrable)
-- Guardrail: G6 SCHEMAFULL
-- Note: Retired client ids and redirect hosts are refused at registration forever. Record id = the value; unique.
-- ============================================================

DEFINE TABLE IF NOT EXISTS oidc_retired_host SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE oidc_retired_host TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS retired_at ON TABLE oidc_retired_host TYPE datetime;
