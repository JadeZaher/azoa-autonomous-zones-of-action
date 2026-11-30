-- ============================================================
-- Table: payout_instruction
-- Aggregate: Payout instruction (spec 3.4, 9.8)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Claimed as sending before the Stripe call; an ambiguous outcome stays sending until find-first.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $payout_instruction_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $payout_instruction_status VALUE ["pending", "failed", "sending", "paid", "voided"];

DEFINE TABLE IF NOT EXISTS payout_instruction SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE payout_instruction TYPE string;
DEFINE FIELD IF NOT EXISTS part_id ON TABLE payout_instruction TYPE record<payout_batch_part>;
DEFINE FIELD IF NOT EXISTS payee_id ON TABLE payout_instruction TYPE record<commerce_payee>;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE payout_instruction TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE payout_instruction TYPE string
    ASSERT $value INSIDE $payout_instruction_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE payout_instruction TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE payout_instruction TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE payout_instruction TYPE int
    ASSERT $value >= 0 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS creation_token ON TABLE payout_instruction TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS status ON TABLE payout_instruction TYPE string
    ASSERT $value INSIDE $payout_instruction_status
    DEFAULT "pending";
DEFINE FIELD IF NOT EXISTS stripe_transfer_id ON TABLE payout_instruction TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE payout_instruction TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE payout_instruction TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS payout_instruction_part_payee
    ON TABLE payout_instruction
    FIELDS part_id, payee_id
    UNIQUE;

DEFINE INDEX IF NOT EXISTS payout_instruction_transfer
    ON TABLE payout_instruction
    FIELDS environment, stripe_account_id, stripe_transfer_id
    UNIQUE;
