-- ============================================================
-- Table: commerce_allocation
-- Aggregate: Allocation of a captured payment (spec 9)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Parties sum to the captured amount; enforced by the allocator, not the schema.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_allocation_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_allocation_party VALUE ["payee", "platform", "affiliate", "tax", "processor_fee", "royalty"];

DEFINE TABLE IF NOT EXISTS commerce_allocation SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_allocation TYPE string;
DEFINE FIELD IF NOT EXISTS order_id ON TABLE commerce_allocation TYPE record<commerce_order>;
DEFINE FIELD IF NOT EXISTS order_line_id ON TABLE commerce_allocation TYPE option<record<commerce_order_line>>;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_allocation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_allocation TYPE string
    ASSERT $value INSIDE $commerce_allocation_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_allocation TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS party ON TABLE commerce_allocation TYPE string
    ASSERT $value INSIDE $commerce_allocation_party;
DEFINE FIELD IF NOT EXISTS payee_id ON TABLE commerce_allocation TYPE option<record<commerce_payee>>;
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE commerce_allocation TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_allocation TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_allocation_order
    ON TABLE commerce_allocation
    FIELDS order_id;
