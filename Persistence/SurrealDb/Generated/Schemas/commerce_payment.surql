-- ============================================================
-- Table: commerce_payment
-- Aggregate: Captured payment (spec 9)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Keyed by the Stripe account as well as the PaymentIntent (I16).
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_payment_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_payment_status VALUE ["paid", "partially_refunded", "refunded", "disputed"];

DEFINE TABLE IF NOT EXISTS commerce_payment SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_payment TYPE string;
DEFINE FIELD IF NOT EXISTS order_id ON TABLE commerce_payment TYPE record<commerce_order>;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_payment TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_payment TYPE string
    ASSERT $value INSIDE $commerce_payment_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_payment TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE commerce_payment TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS stripe_payment_intent_id ON TABLE commerce_payment TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS stripe_charge_id ON TABLE commerce_payment TYPE option<string>;
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE commerce_payment TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS fee_minor ON TABLE commerce_payment TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS currency ON TABLE commerce_payment TYPE string
    ASSERT $value = "USD"
    DEFAULT "USD";
DEFINE FIELD IF NOT EXISTS balance_transaction_id ON TABLE commerce_payment TYPE option<string>;
DEFINE FIELD IF NOT EXISTS available_on ON TABLE commerce_payment TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_payment TYPE string
    ASSERT $value INSIDE $commerce_payment_status
    DEFAULT "paid";
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_payment TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_payment TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_payment_intent
    ON TABLE commerce_payment
    FIELDS environment, stripe_account_id, stripe_payment_intent_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_payment_order
    ON TABLE commerce_payment
    FIELDS order_id;
