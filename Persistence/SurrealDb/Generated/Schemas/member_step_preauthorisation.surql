-- ============================================================
-- Table: member_step_preauthorisation
-- Aggregate: MemberStepPreauthorisation (D3: a member's standing yes for one step kind of one workflow version on one connection)
-- Guardrail: G6 SCHEMAFULL
-- Note: Id = first 32 hex of SHA-256(member|grant|action|version hash|kind). Never written for a never-list kind (ActionStepPolicy.CanPreAuthorise); re-checked at admission. A new published hash voids it; revoked_at ends it.
-- ============================================================

DEFINE TABLE IF NOT EXISTS member_step_preauthorisation SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE member_step_preauthorisation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE member_step_preauthorisation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS grant_id ON TABLE member_step_preauthorisation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS action_id ON TABLE member_step_preauthorisation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS action_name ON TABLE member_step_preauthorisation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS published_version_hash ON TABLE member_step_preauthorisation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS step_kind ON TABLE member_step_preauthorisation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS created_at ON TABLE member_step_preauthorisation TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE member_step_preauthorisation TYPE datetime;
DEFINE FIELD IF NOT EXISTS revoked_at ON TABLE member_step_preauthorisation TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS member_step_preauthorisation_grant
    ON TABLE member_step_preauthorisation
    FIELDS grant_id;
