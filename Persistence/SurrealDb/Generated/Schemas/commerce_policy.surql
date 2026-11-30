-- ============================================================
-- Table: commerce_policy
-- Aggregate: Immutable policy version (spec 7.1)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Hash-chained body per (sub_product, version).
-- ============================================================

DEFINE TABLE IF NOT EXISTS commerce_policy SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_policy TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_policy TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS policy_version ON TABLE commerce_policy TYPE int
    ASSERT $value >= 1;
DEFINE FIELD IF NOT EXISTS body ON TABLE commerce_policy TYPE option<object> FLEXIBLE;
DEFINE FIELD IF NOT EXISTS hash ON TABLE commerce_policy TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS prev_hash ON TABLE commerce_policy TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_policy TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_policy_version
    ON TABLE commerce_policy
    FIELDS sub_product_id, policy_version
    UNIQUE;
