-- ============================================================
-- Table: commerce_connected_account
-- Aggregate: Connected account per person/entity per platform account (spec 7.3)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Shared by all payees of one subject on one Stripe platform account.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_connected_account_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_connected_account_identity_status VALUE ["pending", "approved", "rejected"];
DEFINE PARAM IF NOT EXISTS $commerce_connected_account_capability_status VALUE ["inactive", "active", "restricted"];

DEFINE TABLE IF NOT EXISTS commerce_connected_account SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_connected_account TYPE string;
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_connected_account TYPE string
    ASSERT $value INSIDE $commerce_connected_account_environment;
DEFINE FIELD IF NOT EXISTS platform_account_id ON TABLE commerce_connected_account TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE commerce_connected_account TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS subject ON TABLE commerce_connected_account TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS identity_status ON TABLE commerce_connected_account TYPE string
    ASSERT $value INSIDE $commerce_connected_account_identity_status
    DEFAULT "pending";
DEFINE FIELD IF NOT EXISTS capability_status ON TABLE commerce_connected_account TYPE string
    ASSERT $value INSIDE $commerce_connected_account_capability_status
    DEFAULT "inactive";
DEFINE FIELD IF NOT EXISTS payable_after ON TABLE commerce_connected_account TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS hold ON TABLE commerce_connected_account TYPE bool
    DEFAULT false;
DEFINE FIELD IF NOT EXISTS hold_reason ON TABLE commerce_connected_account TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_connected_account TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_connected_account TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_connected_account_stripe
    ON TABLE commerce_connected_account
    FIELDS environment, platform_account_id, stripe_account_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_connected_account_subject
    ON TABLE commerce_connected_account
    FIELDS environment, platform_account_id, subject
    UNIQUE;
