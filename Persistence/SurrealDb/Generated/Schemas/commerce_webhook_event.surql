-- ============================================================
-- Table: commerce_webhook_event
-- Aggregate: Webhook inbox (spec 8.4)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Duplicate delivery is refused by the unique key; ownership comes from AZOA rows, never the body.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_webhook_event_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_webhook_event_status VALUE ["received", "processed", "ignored_wrong_mode", "quarantined_foreign", "failed"];

DEFINE TABLE IF NOT EXISTS commerce_webhook_event SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_webhook_event TYPE string;
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_webhook_event TYPE string
    ASSERT $value INSIDE $commerce_webhook_event_environment;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE commerce_webhook_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_webhook_event TYPE option<record<commerce_credential_binding>>;
DEFINE FIELD IF NOT EXISTS stripe_event_id ON TABLE commerce_webhook_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS event_type ON TABLE commerce_webhook_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_webhook_event TYPE string
    ASSERT $value INSIDE $commerce_webhook_event_status
    DEFAULT "received";
DEFINE FIELD IF NOT EXISTS received_at ON TABLE commerce_webhook_event TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_webhook_event_inbox
    ON TABLE commerce_webhook_event
    FIELDS environment, stripe_account_id, stripe_event_id
    UNIQUE;
