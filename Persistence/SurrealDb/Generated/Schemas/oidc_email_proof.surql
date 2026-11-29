-- ============================================================
-- Table: oidc_email_proof
-- Aggregate: OidcEmailProof (AZOA-run mailbox proof)
-- Guardrail: G6 SCHEMAFULL
-- Note: One row per user (id = user id N). email_digest is the proven address digest; a later email change no longer matches, so the claim drops. pending_* holds the in-flight code digest.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $oidc_email_proof_method VALUE ["azoa-mailbox"];

DEFINE TABLE IF NOT EXISTS oidc_email_proof SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE oidc_email_proof TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS email_digest ON TABLE oidc_email_proof TYPE option<string>;
DEFINE FIELD IF NOT EXISTS method ON TABLE oidc_email_proof TYPE option<string>
    ASSERT $value INSIDE $oidc_email_proof_method;
DEFINE FIELD IF NOT EXISTS verified_at ON TABLE oidc_email_proof TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS pending_email_digest ON TABLE oidc_email_proof TYPE option<string>;
DEFINE FIELD IF NOT EXISTS pending_code_digest ON TABLE oidc_email_proof TYPE option<string>;
DEFINE FIELD IF NOT EXISTS pending_expires_at ON TABLE oidc_email_proof TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS pending_attempts ON TABLE oidc_email_proof TYPE int
    DEFAULT 0;
