-- ============================================================
-- Table: devkit_code_attempt
-- Aggregate: DevKit pairing-code attempt marker
-- Guardrail: G6 SCHEMAFULL
-- Note: One row per code lookup or decision by a member; a row is removed when the code was found. Rows still present inside the window are wrong guesses. See Services/DevKit/AGENTS.md.
-- ============================================================

DEFINE TABLE IF NOT EXISTS devkit_code_attempt SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE devkit_code_attempt TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS member_key ON TABLE devkit_code_attempt TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS attempted_at ON TABLE devkit_code_attempt TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS devkit_code_attempt_member
    ON TABLE devkit_code_attempt
    FIELDS member_key, attempted_at;
