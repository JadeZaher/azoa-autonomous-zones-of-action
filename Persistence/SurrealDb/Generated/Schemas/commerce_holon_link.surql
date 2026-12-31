-- ============================================================
-- Table: commerce_holon_link
-- Aggregate: Commerce entity to holon projection link (spec 7.1)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Explicit mapping between a commerce domain entity and its projected holon node. Authority stays on the commerce tables; holons are projections.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_holon_link_entity_kind VALUE ["broker", "sub_product", "payee", "hold", "subscription"];
DEFINE PARAM IF NOT EXISTS $commerce_holon_link_environment VALUE ["test", "live"];

DEFINE TABLE IF NOT EXISTS commerce_holon_link SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_holon_link TYPE string;
DEFINE FIELD IF NOT EXISTS entity_kind ON TABLE commerce_holon_link TYPE string
    ASSERT $value INSIDE $commerce_holon_link_entity_kind;
DEFINE FIELD IF NOT EXISTS entity_id ON TABLE commerce_holon_link TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS broker_id ON TABLE commerce_holon_link TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_holon_link TYPE option<string>;
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_holon_link TYPE string
    ASSERT $value INSIDE $commerce_holon_link_environment;
DEFINE FIELD IF NOT EXISTS holon_id ON TABLE commerce_holon_link TYPE record<holon>;
DEFINE FIELD IF NOT EXISTS holon_type ON TABLE commerce_holon_link TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS parent_holon_id ON TABLE commerce_holon_link TYPE option<record<holon>>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_holon_link TYPE datetime;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE commerce_holon_link TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_holon_link_entity
    ON TABLE commerce_holon_link
    FIELDS entity_kind, entity_id, environment
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_holon_link_holon
    ON TABLE commerce_holon_link
    FIELDS holon_id;

DEFINE INDEX IF NOT EXISTS commerce_holon_link_scope
    ON TABLE commerce_holon_link
    FIELDS broker_id, sub_product_id, environment, entity_kind;
