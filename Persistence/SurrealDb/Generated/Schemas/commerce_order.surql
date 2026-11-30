-- ============================================================
-- Table: commerce_order
-- Aggregate: Order (spec 9)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: request_key plus request_hash make order creation idempotent; policy_version is pinned at creation.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_order_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_order_status VALUE ["open", "paid", "delivered", "completed", "canceled", "refunded"];

DEFINE TABLE IF NOT EXISTS commerce_order SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_order TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_order TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_order TYPE string
    ASSERT $value INSIDE $commerce_order_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_order TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS request_key ON TABLE commerce_order TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS request_hash ON TABLE commerce_order TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS policy_version ON TABLE commerce_order TYPE int
    ASSERT $value >= 1;
DEFINE FIELD IF NOT EXISTS buyer_user_id ON TABLE commerce_order TYPE option<string>;
DEFINE FIELD IF NOT EXISTS total_minor ON TABLE commerce_order TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS currency ON TABLE commerce_order TYPE string
    ASSERT $value = "USD"
    DEFAULT "USD";
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_order TYPE string
    ASSERT $value INSIDE $commerce_order_status
    DEFAULT "open";
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_order TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_order TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_order_request
    ON TABLE commerce_order
    FIELDS sub_product_id, environment, request_key
    UNIQUE;
