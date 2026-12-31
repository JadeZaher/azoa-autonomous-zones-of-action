-- ============================================================
-- Table: commerce_subscription
-- Aggregate: Commerce subscription
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Tracks recurring subscription checkout and lifecycle state. Unique indexes on stripe_subscription_id and stripe_checkout_session_id are partial until Stripe assigns those ids.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_subscription_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_subscription_status VALUE ["pending", "incomplete", "incomplete_expired", "trialing", "active", "past_due", "canceled", "unpaid", "paused"];

DEFINE TABLE IF NOT EXISTS commerce_subscription SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_subscription TYPE string;
DEFINE FIELD IF NOT EXISTS broker_id ON TABLE commerce_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_subscription TYPE string
    ASSERT $value INSIDE $commerce_subscription_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_subscription TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE commerce_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS external_reference_id ON TABLE commerce_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS stripe_subscription_id ON TABLE commerce_subscription TYPE option<string>;
DEFINE FIELD IF NOT EXISTS stripe_checkout_session_id ON TABLE commerce_subscription TYPE option<string>;
DEFINE FIELD IF NOT EXISTS stripe_customer_id ON TABLE commerce_subscription TYPE option<string>;
DEFINE FIELD IF NOT EXISTS price_id ON TABLE commerce_subscription TYPE option<string>;
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_subscription TYPE string
    ASSERT $value INSIDE $commerce_subscription_status
    DEFAULT "pending";
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE commerce_subscription TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS currency ON TABLE commerce_subscription TYPE string
    ASSERT $value != NONE AND $value != ""
    DEFAULT "usd";
DEFINE FIELD IF NOT EXISTS payee_id ON TABLE commerce_subscription TYPE option<record<commerce_payee>>;
DEFINE FIELD IF NOT EXISTS cancel_at_period_end ON TABLE commerce_subscription TYPE bool
    DEFAULT false;
DEFINE FIELD IF NOT EXISTS current_period_end ON TABLE commerce_subscription TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS holon_id ON TABLE commerce_subscription TYPE option<string>;
DEFINE FIELD IF NOT EXISTS last_error ON TABLE commerce_subscription TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_subscription TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_subscription TYPE datetime;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE commerce_subscription TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_subscription_stripe_id
    ON TABLE commerce_subscription
    FIELDS environment, stripe_account_id, stripe_subscription_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_subscription_checkout_session
    ON TABLE commerce_subscription
    FIELDS environment, stripe_account_id, stripe_checkout_session_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_subscription_external_ref
    ON TABLE commerce_subscription
    FIELDS broker_id, sub_product_id, environment, external_reference_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_subscription_scope
    ON TABLE commerce_subscription
    FIELDS sub_product_id, environment, status;
