-- ============================================================
-- Table: sub_product_state
-- Aggregate: Sub-product authority row (spec 7.1)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: CAS authority for lifecycle, active policy and switches; the holon is a projection.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $sub_product_state_state VALUE ["registered", "configuring", "verifying", "test", "live", "frozen", "offboarding", "offboarded"];
DEFINE PARAM IF NOT EXISTS $sub_product_state_circuit VALUE ["closed", "open", "half_open"];

DEFINE TABLE IF NOT EXISTS sub_product_state SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE sub_product_state TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE sub_product_state TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS state ON TABLE sub_product_state TYPE string
    ASSERT $value INSIDE $sub_product_state_state
    DEFAULT "registered";
DEFINE FIELD IF NOT EXISTS active_policy_version ON TABLE sub_product_state TYPE option<int>;
DEFINE FIELD IF NOT EXISTS identity_tenant_id ON TABLE sub_product_state TYPE option<string>;
DEFINE FIELD IF NOT EXISTS capabilities ON TABLE sub_product_state TYPE option<object> FLEXIBLE;
DEFINE FIELD IF NOT EXISTS switches ON TABLE sub_product_state TYPE option<object> FLEXIBLE;
DEFINE FIELD IF NOT EXISTS circuit ON TABLE sub_product_state TYPE string
    ASSERT $value INSIDE $sub_product_state_circuit
    DEFAULT "closed";
DEFINE FIELD IF NOT EXISTS version ON TABLE sub_product_state TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE sub_product_state TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS sub_product_state_sub_product
    ON TABLE sub_product_state
    FIELDS sub_product_id
    UNIQUE;
