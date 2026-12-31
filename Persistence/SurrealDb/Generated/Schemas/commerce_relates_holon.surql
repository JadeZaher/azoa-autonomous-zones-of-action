-- ============================================================
-- Table: commerce_relates_holon
-- Aggregate: Commerce holon graph RELATE edges (spec 7.1)
-- Guardrail: G6 SCHEMAFULL; native RELATION table connecting projected commerce holons for graph traversal.
-- Note: Mirrors parent/peer projections between Commerce* holons using native SurrealDB RELATION edges. Modeled after executes/forked_from.
-- ============================================================

DEFINE TABLE IF NOT EXISTS commerce_relates_holon TYPE RELATION FROM holon TO holon SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS kind ON TABLE commerce_relates_holon TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_relates_holon TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_relates_holon_unique
    ON TABLE commerce_relates_holon
    FIELDS in, out, kind
    UNIQUE;
