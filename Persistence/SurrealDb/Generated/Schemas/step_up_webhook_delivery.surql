-- ============================================================
-- Table: step_up_webhook_delivery
-- Aggregate: StepUpWebhookDelivery (outbox row for the signed decision webhook)
-- Guardrail: G6 SCHEMAFULL
-- Note: Outbox: inserted when an approval becomes terminal and the client has step_up_webhook_url. The pollable approval status stays the truth; a failed delivery never changes it.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $step_up_webhook_delivery_state VALUE ["pending", "delivered", "failed"];

DEFINE TABLE IF NOT EXISTS step_up_webhook_delivery SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE step_up_webhook_delivery TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS approval_id ON TABLE step_up_webhook_delivery TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_id ON TABLE step_up_webhook_delivery TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS url ON TABLE step_up_webhook_delivery TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS payload_json ON TABLE step_up_webhook_delivery TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS state ON TABLE step_up_webhook_delivery TYPE string
    ASSERT $value INSIDE $step_up_webhook_delivery_state;
DEFINE FIELD IF NOT EXISTS attempts ON TABLE step_up_webhook_delivery TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS next_attempt_at ON TABLE step_up_webhook_delivery TYPE datetime;
DEFINE FIELD IF NOT EXISTS lease_token ON TABLE step_up_webhook_delivery TYPE option<string>;
DEFINE FIELD IF NOT EXISTS lease_expires_at ON TABLE step_up_webhook_delivery TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS state_version ON TABLE step_up_webhook_delivery TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE step_up_webhook_delivery TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS step_up_webhook_delivery_due
    ON TABLE step_up_webhook_delivery
    FIELDS state, next_attempt_at;

DEFINE INDEX IF NOT EXISTS step_up_webhook_delivery_approval
    ON TABLE step_up_webhook_delivery
    FIELDS approval_id
    UNIQUE;
