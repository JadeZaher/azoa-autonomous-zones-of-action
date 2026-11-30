-- ============================================================
-- Table: account_send_slot
-- Aggregate: Per-Stripe-account send slot (spec 9.8)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: The broker account's row is the node slot.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $account_send_slot_environment VALUE ["test", "live"];

DEFINE TABLE IF NOT EXISTS account_send_slot SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE account_send_slot TYPE string;
DEFINE FIELD IF NOT EXISTS environment ON TABLE account_send_slot TYPE string
    ASSERT $value INSIDE $account_send_slot_environment;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE account_send_slot TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS holder ON TABLE account_send_slot TYPE option<string>;
DEFINE FIELD IF NOT EXISTS reserved_minor ON TABLE account_send_slot TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS version ON TABLE account_send_slot TYPE int
    DEFAULT 0;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS account_send_slot_account
    ON TABLE account_send_slot
    FIELDS environment, stripe_account_id
    UNIQUE;
