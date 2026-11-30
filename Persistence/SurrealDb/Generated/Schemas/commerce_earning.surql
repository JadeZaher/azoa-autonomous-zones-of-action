-- ============================================================
-- Table: commerce_earning
-- Aggregate: Payee earning (spec 9)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: One earning per allocation; release is blocked by an open refund.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_earning_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_earning_status VALUE ["accrued", "held", "releasable", "instructed", "paid", "reversed"];

DEFINE TABLE IF NOT EXISTS commerce_earning SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_earning TYPE string;
DEFINE FIELD IF NOT EXISTS allocation_id ON TABLE commerce_earning TYPE record<commerce_allocation>;
DEFINE FIELD IF NOT EXISTS order_id ON TABLE commerce_earning TYPE record<commerce_order>;
DEFINE FIELD IF NOT EXISTS payee_id ON TABLE commerce_earning TYPE record<commerce_payee>;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_earning TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_earning TYPE string
    ASSERT $value INSIDE $commerce_earning_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_earning TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE commerce_earning TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_earning TYPE string
    ASSERT $value INSIDE $commerce_earning_status
    DEFAULT "accrued";
DEFINE FIELD IF NOT EXISTS release_after ON TABLE commerce_earning TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_earning TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_earning TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_earning_allocation
    ON TABLE commerce_earning
    FIELDS allocation_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_earning_payee
    ON TABLE commerce_earning
    FIELDS payee_id, status;
