-- ============================================================
-- Table: step_up_enrolment_token
-- Aggregate: StepUpEnrolmentToken (single-use device enrolment grant)
-- Guardrail: G6 SCHEMAFULL
-- Note: Record id is the hex of the token digest, so redemption is a single keyed CAS on consumed_at = NONE. approval_id is set for a second device and must be approved before redemption.
-- ============================================================

DEFINE TABLE IF NOT EXISTS step_up_enrolment_token SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE step_up_enrolment_token TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE step_up_enrolment_token TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE step_up_enrolment_token TYPE datetime;
DEFINE FIELD IF NOT EXISTS consumed_at ON TABLE step_up_enrolment_token TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS approval_id ON TABLE step_up_enrolment_token TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE step_up_enrolment_token TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS step_up_enrolment_token_user
    ON TABLE step_up_enrolment_token
    FIELDS user_id;
