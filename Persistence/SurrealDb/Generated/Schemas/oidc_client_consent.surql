-- ============================================================
-- Table: oidc_client_consent
-- Aggregate: OidcClientConsent (user consent per client)
-- Guardrail: G6 SCHEMAFULL
-- Note: Record id = SHA-256(user|client). share_azoa_id gates the azoa_id claim for non-first-party clients.
-- ============================================================

DEFINE TABLE IF NOT EXISTS oidc_client_consent SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE oidc_client_consent TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE oidc_client_consent TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_id ON TABLE oidc_client_consent TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS share_azoa_id ON TABLE oidc_client_consent TYPE bool;
DEFINE FIELD IF NOT EXISTS granted_scopes ON TABLE oidc_client_consent TYPE string;
DEFINE FIELD IF NOT EXISTS granted_at ON TABLE oidc_client_consent TYPE datetime;
DEFINE FIELD IF NOT EXISTS revoked_at ON TABLE oidc_client_consent TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS oidc_client_consent_user
    ON TABLE oidc_client_consent
    FIELDS user_id;
