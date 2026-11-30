-- ============================================================
-- Table: payout_batch
-- Aggregate: Payout batch (spec 9.8)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Approved in parts; the digest is re-derived at send.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $payout_batch_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $payout_batch_status VALUE ["draft", "approved", "sending", "complete", "canceled"];

DEFINE TABLE IF NOT EXISTS payout_batch SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE payout_batch TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE payout_batch TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE payout_batch TYPE string
    ASSERT $value INSIDE $payout_batch_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE payout_batch TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS status ON TABLE payout_batch TYPE string
    ASSERT $value INSIDE $payout_batch_status
    DEFAULT "draft";
DEFINE FIELD IF NOT EXISTS digest ON TABLE payout_batch TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE payout_batch TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE payout_batch TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS payout_batch_scope
    ON TABLE payout_batch
    FIELDS sub_product_id, environment, status;
