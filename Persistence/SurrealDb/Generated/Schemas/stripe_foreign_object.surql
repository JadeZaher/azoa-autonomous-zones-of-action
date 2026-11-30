-- ============================================================
-- Table: stripe_foreign_object
-- Aggregate: Quarantined foreign Stripe object (spec 8.4)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Objects with no AZOA row are counted, never acted on.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $stripe_foreign_object_environment VALUE ["test", "live"];

DEFINE TABLE IF NOT EXISTS stripe_foreign_object SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE stripe_foreign_object TYPE string;
DEFINE FIELD IF NOT EXISTS environment ON TABLE stripe_foreign_object TYPE string
    ASSERT $value INSIDE $stripe_foreign_object_environment;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE stripe_foreign_object TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS object_type ON TABLE stripe_foreign_object TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS stripe_id ON TABLE stripe_foreign_object TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS hints ON TABLE stripe_foreign_object TYPE option<object> FLEXIBLE;
DEFINE FIELD IF NOT EXISTS first_seen ON TABLE stripe_foreign_object TYPE datetime;
DEFINE FIELD IF NOT EXISTS count ON TABLE stripe_foreign_object TYPE int
    ASSERT $value >= 1
    DEFAULT 1;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS stripe_foreign_object_ref
    ON TABLE stripe_foreign_object
    FIELDS environment, stripe_account_id, stripe_id
    UNIQUE;
