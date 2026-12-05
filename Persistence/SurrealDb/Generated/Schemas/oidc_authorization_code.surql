-- ============================================================
-- Table: oidc_authorization_code
-- Aggregate: OidcAuthorizationCode (single-use code)
-- Guardrail: G6 SCHEMAFULL
-- Note: Record id is the lowercase hex SHA-256 of the code; the code itself is never stored. consumed_at is the single-use CAS; access_jti/revoked_at implement replay revocation and leave-site.
-- ============================================================

DEFINE TABLE IF NOT EXISTS oidc_authorization_code SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE oidc_authorization_code TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_id ON TABLE oidc_authorization_code TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE oidc_authorization_code TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS redirect_uri ON TABLE oidc_authorization_code TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS code_challenge ON TABLE oidc_authorization_code TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS nonce ON TABLE oidc_authorization_code TYPE string;
DEFINE FIELD IF NOT EXISTS scope ON TABLE oidc_authorization_code TYPE string;
DEFINE FIELD IF NOT EXISTS auth_time ON TABLE oidc_authorization_code TYPE int;
DEFINE FIELD IF NOT EXISTS share_azoa_id ON TABLE oidc_authorization_code TYPE bool;
DEFINE FIELD IF NOT EXISTS resource ON TABLE oidc_authorization_code TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE oidc_authorization_code TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE oidc_authorization_code TYPE datetime;
DEFINE FIELD IF NOT EXISTS consumed_at ON TABLE oidc_authorization_code TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS access_jti ON TABLE oidc_authorization_code TYPE option<string>;
DEFINE FIELD IF NOT EXISTS revoked_at ON TABLE oidc_authorization_code TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS oidc_authorization_code_jti
    ON TABLE oidc_authorization_code
    FIELDS access_jti;

DEFINE INDEX IF NOT EXISTS oidc_authorization_code_user_client
    ON TABLE oidc_authorization_code
    FIELDS user_id, client_id;
