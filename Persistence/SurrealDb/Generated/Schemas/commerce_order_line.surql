-- ============================================================
-- Table: commerce_order_line
-- Aggregate: Order line (spec 9)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: work_id and attributed_payee_id are frozen from the catalog item at order time.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_order_line_environment VALUE ["test", "live"];

DEFINE TABLE IF NOT EXISTS commerce_order_line SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_order_line TYPE string;
DEFINE FIELD IF NOT EXISTS order_id ON TABLE commerce_order_line TYPE record<commerce_order>;
DEFINE FIELD IF NOT EXISTS line_no ON TABLE commerce_order_line TYPE int
    ASSERT $value >= 1;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_order_line TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_order_line TYPE string
    ASSERT $value INSIDE $commerce_order_line_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_order_line TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS product_ref ON TABLE commerce_order_line TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS payee_id ON TABLE commerce_order_line TYPE option<record<commerce_payee>>;
DEFINE FIELD IF NOT EXISTS quantity ON TABLE commerce_order_line TYPE int
    ASSERT $value >= 1;
DEFINE FIELD IF NOT EXISTS unit_minor ON TABLE commerce_order_line TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE commerce_order_line TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS currency ON TABLE commerce_order_line TYPE string
    ASSERT $value = "USD"
    DEFAULT "USD";
DEFINE FIELD IF NOT EXISTS work_id ON TABLE commerce_order_line TYPE option<string>;
DEFINE FIELD IF NOT EXISTS attributed_payee_id ON TABLE commerce_order_line TYPE option<record<commerce_payee>>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_order_line_no
    ON TABLE commerce_order_line
    FIELDS order_id, line_no
    UNIQUE;
