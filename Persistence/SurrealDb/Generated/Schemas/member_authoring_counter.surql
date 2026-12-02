-- ============================================================
-- Table: member_authoring_counter
-- Aggregate: Per-member authoring caps (workflows, publishes, blueprints, step presets)
-- Guardrail: G6 SCHEMAFULL
-- Note: One row per (member, kind), changed only by a version compare-and-set so parallel callers cannot exceed a cap. Rows are never deleted with the workflows they count, so delete-and-recreate does not reset a cap. See Managers/AGENTS.md §member-authoring.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $member_authoring_counter_kind VALUE ["workflow", "publish", "blueprint", "preset"];

DEFINE TABLE IF NOT EXISTS member_authoring_counter SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE member_authoring_counter TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE member_authoring_counter TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS kind ON TABLE member_authoring_counter TYPE string
    ASSERT $value INSIDE $member_authoring_counter_kind;
DEFINE FIELD IF NOT EXISTS count ON TABLE member_authoring_counter TYPE int;
DEFINE FIELD IF NOT EXISTS window_start ON TABLE member_authoring_counter TYPE datetime;
DEFINE FIELD IF NOT EXISTS version ON TABLE member_authoring_counter TYPE int;
