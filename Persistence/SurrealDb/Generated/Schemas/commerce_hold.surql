-- ============================================================
-- Table: commerce_hold
-- Aggregate: Manual-capture card hold (escrow)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Keyed by (environment, stripe_account_id, payment_intent_id) for ownership lookups and by (broker_id, sub_product_id, environment, external_reference_id) for idempotent creation.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_hold_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_hold_status VALUE ["requires_payment_method", "requires_confirmation", "requires_action", "processing", "requires_capture", "captured", "partially_refunded", "refunded", "canceled", "disputed", "failed"];

DEFINE TABLE IF NOT EXISTS commerce_hold SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_hold TYPE string;
DEFINE FIELD IF NOT EXISTS broker_id ON TABLE commerce_hold TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_hold TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_hold TYPE string
    ASSERT $value INSIDE $commerce_hold_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_hold TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE commerce_hold TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS external_reference_id ON TABLE commerce_hold TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS payment_intent_id ON TABLE commerce_hold TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS charge_id ON TABLE commerce_hold TYPE option<string>;
DEFINE FIELD IF NOT EXISTS customer_id ON TABLE commerce_hold TYPE option<string>;
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE commerce_hold TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS captured_minor ON TABLE commerce_hold TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS refunded_minor ON TABLE commerce_hold TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS transferred_minor ON TABLE commerce_hold TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS currency ON TABLE commerce_hold TYPE string
    ASSERT $value != NONE AND $value != ""
    DEFAULT "usd";
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_hold TYPE string
    ASSERT $value INSIDE $commerce_hold_status
    DEFAULT "requires_payment_method";
DEFINE FIELD IF NOT EXISTS payee_id ON TABLE commerce_hold TYPE option<record<commerce_payee>>;
DEFINE FIELD IF NOT EXISTS holon_id ON TABLE commerce_hold TYPE option<string>;
DEFINE FIELD IF NOT EXISTS transfer_group ON TABLE commerce_hold TYPE option<string>;
DEFINE FIELD IF NOT EXISTS last_error ON TABLE commerce_hold TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_hold TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_hold TYPE datetime;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE commerce_hold TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE commerce_hold TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_hold_intent
    ON TABLE commerce_hold
    FIELDS environment, stripe_account_id, payment_intent_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_hold_external_ref
    ON TABLE commerce_hold
    FIELDS broker_id, sub_product_id, environment, external_reference_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_hold_scope
    ON TABLE commerce_hold
    FIELDS sub_product_id, environment, status;
