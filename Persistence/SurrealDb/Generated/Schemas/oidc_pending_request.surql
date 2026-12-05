-- ============================================================
-- Table: oidc_pending_request
-- Aggregate: OidcPendingRequest (parked authorize or end-session request)
-- Guardrail: G6 SCHEMAFULL
-- Note: The frontend only ever sees the opaque id. Deleted on completion (single use).
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $oidc_pending_request_kind VALUE ["authorize", "end_session"];

DEFINE TABLE IF NOT EXISTS oidc_pending_request SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE oidc_pending_request TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS kind ON TABLE oidc_pending_request TYPE string
    ASSERT $value INSIDE $oidc_pending_request_kind;
DEFINE FIELD IF NOT EXISTS client_id ON TABLE oidc_pending_request TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS redirect_uri ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS state ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS scope ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS nonce ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS code_challenge ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS prompt ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS signup_claimed ON TABLE oidc_pending_request TYPE bool;
DEFINE FIELD IF NOT EXISTS resource ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS client_name ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS client_host ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE oidc_pending_request TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE oidc_pending_request TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS oidc_pending_request_expiry
    ON TABLE oidc_pending_request
    FIELDS expires_at;
