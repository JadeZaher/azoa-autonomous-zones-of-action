-- ============================================================
-- Table: email_outbox
-- Aggregate: EmailOutbox
-- Guardrail: G6 SCHEMAFULL; audit copy of mail sent through a provider
-- Note: One row per message handed to a real mail provider. The body is DataProtection-protected and REDACTED (no invite token, claim token or code); the recipient is stored masked. status queued -> sent|failed. See Services/Auth/AGENTS.md section email.
-- ============================================================

DEFINE TABLE IF NOT EXISTS email_outbox SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE email_outbox TYPE string;
DEFINE FIELD IF NOT EXISTS kind ON TABLE email_outbox TYPE string;
DEFINE FIELD IF NOT EXISTS to_masked ON TABLE email_outbox TYPE string;
DEFINE FIELD IF NOT EXISTS subject ON TABLE email_outbox TYPE string;
DEFINE FIELD IF NOT EXISTS protected_message ON TABLE email_outbox TYPE string;
DEFINE FIELD IF NOT EXISTS provider ON TABLE email_outbox TYPE string;
DEFINE FIELD IF NOT EXISTS status ON TABLE email_outbox TYPE string;
DEFINE FIELD IF NOT EXISTS provider_message_id ON TABLE email_outbox TYPE option<string>;
DEFINE FIELD IF NOT EXISTS error_code ON TABLE email_outbox TYPE option<string>;
DEFINE FIELD IF NOT EXISTS attempts ON TABLE email_outbox TYPE int;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE email_outbox TYPE datetime;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE email_outbox TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS email_outbox_created
    ON TABLE email_outbox
    FIELDS created_at;
