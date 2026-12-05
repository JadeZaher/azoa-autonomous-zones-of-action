-- ============================================================
-- Table: oidc_client
-- Aggregate: OidcClient (registered relying party)
-- Guardrail: G6 SCHEMAFULL
-- Note: Registered by an operator. Redirect URIs match exactly (ordinal). Secret is an OpaqueTokenDigest, never plaintext. Retired clients are refused everywhere.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $oidc_client_token_endpoint_auth_method VALUE ["none", "client_secret_basic"];
DEFINE PARAM IF NOT EXISTS $oidc_client_status VALUE ["active", "retired"];

DEFINE TABLE IF NOT EXISTS oidc_client SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE oidc_client TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS display_name ON TABLE oidc_client TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS verified_domain ON TABLE oidc_client TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS tenant_id ON TABLE oidc_client TYPE option<string>;
DEFINE FIELD IF NOT EXISTS first_party ON TABLE oidc_client TYPE bool;
DEFINE FIELD IF NOT EXISTS allow_signup ON TABLE oidc_client TYPE bool;
DEFINE FIELD IF NOT EXISTS mcp_connector ON TABLE oidc_client TYPE bool;
DEFINE FIELD IF NOT EXISTS token_endpoint_auth_method ON TABLE oidc_client TYPE string
    ASSERT $value INSIDE $oidc_client_token_endpoint_auth_method;
DEFINE FIELD IF NOT EXISTS secret_digest ON TABLE oidc_client TYPE option<string>;
DEFINE FIELD IF NOT EXISTS redirect_uris ON TABLE oidc_client TYPE array<string>;
DEFINE FIELD IF NOT EXISTS post_logout_redirect_uris ON TABLE oidc_client TYPE array<string>;
DEFINE FIELD IF NOT EXISTS step_up_webhook_url ON TABLE oidc_client TYPE option<string>;
DEFINE FIELD IF NOT EXISTS status ON TABLE oidc_client TYPE string
    ASSERT $value INSIDE $oidc_client_status;
DEFINE FIELD IF NOT EXISTS dns_verified_at ON TABLE oidc_client TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE oidc_client TYPE datetime;
DEFINE FIELD IF NOT EXISTS retired_at ON TABLE oidc_client TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS oidc_client_tenant
    ON TABLE oidc_client
    FIELDS tenant_id;

DEFINE INDEX IF NOT EXISTS oidc_client_status
    ON TABLE oidc_client
    FIELDS status;
