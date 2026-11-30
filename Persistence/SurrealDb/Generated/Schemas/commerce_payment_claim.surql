-- ============================================================
-- Table: commerce_payment_claim
-- Aggregate: Claim before Stripe call (I1)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: One claim per order; token-bound key azoa-cx-<kind>-<rowId>-<creationToken>.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_payment_claim_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_payment_claim_status VALUE ["claimed", "created", "abandoned"];

DEFINE TABLE IF NOT EXISTS commerce_payment_claim SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_payment_claim TYPE string;
DEFINE FIELD IF NOT EXISTS order_id ON TABLE commerce_payment_claim TYPE record<commerce_order>;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_payment_claim TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_payment_claim TYPE string
    ASSERT $value INSIDE $commerce_payment_claim_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_payment_claim TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE commerce_payment_claim TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS creation_token ON TABLE commerce_payment_claim TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_payment_claim TYPE string
    ASSERT $value INSIDE $commerce_payment_claim_status
    DEFAULT "claimed";
DEFINE FIELD IF NOT EXISTS stripe_checkout_session_id ON TABLE commerce_payment_claim TYPE option<string>;
DEFINE FIELD IF NOT EXISTS stripe_payment_intent_id ON TABLE commerce_payment_claim TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_payment_claim TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_payment_claim TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_payment_claim_order
    ON TABLE commerce_payment_claim
    FIELDS order_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_payment_claim_intent
    ON TABLE commerce_payment_claim
    FIELDS environment, stripe_account_id, stripe_payment_intent_id
    UNIQUE;
