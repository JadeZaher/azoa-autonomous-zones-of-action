-- ============================================================
-- Table: commerce_refund
-- Aggregate: Refund (spec 9.3)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: awaiting_funds and awaiting_credentials are waiting states: recorded, nothing sent.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_refund_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_refund_status VALUE ["requested", "awaiting_funds", "awaiting_credentials", "pending", "succeeded", "failed", "canceled"];

DEFINE TABLE IF NOT EXISTS commerce_refund SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_refund TYPE string;
DEFINE FIELD IF NOT EXISTS order_id ON TABLE commerce_refund TYPE record<commerce_order>;
DEFINE FIELD IF NOT EXISTS payment_id ON TABLE commerce_refund TYPE record<commerce_payment>;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_refund TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_refund TYPE string
    ASSERT $value INSIDE $commerce_refund_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_refund TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE commerce_refund TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS request_key ON TABLE commerce_refund TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS creation_token ON TABLE commerce_refund TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE commerce_refund TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_refund TYPE string
    ASSERT $value INSIDE $commerce_refund_status
    DEFAULT "requested";
DEFINE FIELD IF NOT EXISTS stripe_refund_id ON TABLE commerce_refund TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_refund TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_refund TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_refund_request
    ON TABLE commerce_refund
    FIELDS order_id, request_key
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_refund_stripe
    ON TABLE commerce_refund
    FIELDS environment, stripe_account_id, stripe_refund_id
    UNIQUE;
