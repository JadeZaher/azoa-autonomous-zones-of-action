-- ============================================================
-- Table: oidc_signing_key
-- Aggregate: OidcSigningKey (ES256 key)
-- Guardrail: G6 SCHEMAFULL
-- Note: private_key_protected is DataProtection ciphertext of the PKCS#8 key. Record id = kid. States: active -> retiring -> retired.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $oidc_signing_key_purpose VALUE ["oidc", "webhook"];
DEFINE PARAM IF NOT EXISTS $oidc_signing_key_state VALUE ["active", "retiring", "retired"];

DEFINE TABLE IF NOT EXISTS oidc_signing_key SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE oidc_signing_key TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS purpose ON TABLE oidc_signing_key TYPE string
    ASSERT $value INSIDE $oidc_signing_key_purpose;
DEFINE FIELD IF NOT EXISTS state ON TABLE oidc_signing_key TYPE string
    ASSERT $value INSIDE $oidc_signing_key_state;
DEFINE FIELD IF NOT EXISTS private_key_protected ON TABLE oidc_signing_key TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS public_x ON TABLE oidc_signing_key TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS public_y ON TABLE oidc_signing_key TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS created_at ON TABLE oidc_signing_key TYPE datetime;
DEFINE FIELD IF NOT EXISTS retiring_at ON TABLE oidc_signing_key TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS retire_after ON TABLE oidc_signing_key TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS oidc_signing_key_purpose_state
    ON TABLE oidc_signing_key
    FIELDS purpose, state;
