-- ============================================================
-- Table: devkit_code_attempt
-- Aggregate: DevKit pairing-code attempt counter
-- Guardrail: G6 SCHEMAFULL
-- Note: One counter row per member per fixed time window (key = member id + window number). Incremented by compare-and-set; nothing is written once the ceiling is reached. Swept after the window. See Services/DevKit/AGENTS.md.
-- ============================================================

DEFINE TABLE IF NOT EXISTS devkit_code_attempt SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE devkit_code_attempt TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS member_key ON TABLE devkit_code_attempt TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS window_start ON TABLE devkit_code_attempt TYPE datetime;
DEFINE FIELD IF NOT EXISTS attempts ON TABLE devkit_code_attempt TYPE int;
