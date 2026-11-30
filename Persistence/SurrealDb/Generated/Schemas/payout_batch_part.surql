-- ============================================================
-- Table: payout_batch_part
-- Aggregate: Payout batch part (spec 9.8)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: At most 50 lines and 64 KiB per approved part.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $payout_batch_part_status VALUE ["held", "approved", "sending", "sent", "canceled"];

DEFINE TABLE IF NOT EXISTS payout_batch_part SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE payout_batch_part TYPE string;
DEFINE FIELD IF NOT EXISTS batch_id ON TABLE payout_batch_part TYPE record<payout_batch>;
DEFINE FIELD IF NOT EXISTS part_no ON TABLE payout_batch_part TYPE int
    ASSERT $value >= 1;
DEFINE FIELD IF NOT EXISTS status ON TABLE payout_batch_part TYPE string
    ASSERT $value INSIDE $payout_batch_part_status
    DEFAULT "held";
DEFINE FIELD IF NOT EXISTS line_count ON TABLE payout_batch_part TYPE int
    ASSERT $value >= 0 AND $value <= 50;
DEFINE FIELD IF NOT EXISTS detail_bytes ON TABLE payout_batch_part TYPE int
    ASSERT $value >= 0 AND $value <= 65536;
DEFINE FIELD IF NOT EXISTS approved_digest ON TABLE payout_batch_part TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE payout_batch_part TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE payout_batch_part TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS payout_batch_part_no
    ON TABLE payout_batch_part
    FIELDS batch_id, part_no
    UNIQUE;
