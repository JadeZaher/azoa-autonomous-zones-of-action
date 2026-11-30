-- ============================================================
-- Table: commerce_catalog_item
-- Aggregate: Catalog item (spec 9)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: work_id and attributed_payee_id are the nullable attribution seam (O30): stored, read by no allocation.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_catalog_item_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_catalog_item_item_class VALUE ["goods", "security_like", "token", "share", "ico_like", "crowdfunding"];

DEFINE TABLE IF NOT EXISTS commerce_catalog_item SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_catalog_item TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_catalog_item TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_catalog_item TYPE string
    ASSERT $value INSIDE $commerce_catalog_item_environment;
DEFINE FIELD IF NOT EXISTS product_ref ON TABLE commerce_catalog_item TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS payee_id ON TABLE commerce_catalog_item TYPE option<record<commerce_payee>>;
DEFINE FIELD IF NOT EXISTS unit_minor ON TABLE commerce_catalog_item TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS currency ON TABLE commerce_catalog_item TYPE string
    ASSERT $value = "USD"
    DEFAULT "USD";
DEFINE FIELD IF NOT EXISTS tax_code ON TABLE commerce_catalog_item TYPE option<string>;
DEFINE FIELD IF NOT EXISTS item_class ON TABLE commerce_catalog_item TYPE string
    ASSERT $value INSIDE $commerce_catalog_item_item_class
    DEFAULT "goods";
DEFINE FIELD IF NOT EXISTS work_id ON TABLE commerce_catalog_item TYPE option<string>;
DEFINE FIELD IF NOT EXISTS attributed_payee_id ON TABLE commerce_catalog_item TYPE option<record<commerce_payee>>;
DEFINE FIELD IF NOT EXISTS active ON TABLE commerce_catalog_item TYPE bool
    DEFAULT true;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_catalog_item TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_catalog_item TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_catalog_item_ref
    ON TABLE commerce_catalog_item
    FIELDS sub_product_id, environment, product_ref
    UNIQUE;
