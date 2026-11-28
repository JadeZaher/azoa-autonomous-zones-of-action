-- ============================================================
-- Table: step_up_device
-- Aggregate: StepUpDevice (enrolled approval device)
-- Guardrail: G6 SCHEMAFULL
-- Note: Private identity table: absent from SearchableEntityType, HolonQueryRequest and the MCP allow-list. token_digest is an OpaqueTokenDigest; the raw device token is shown once. keys_json holds public keys only.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $step_up_device_state VALUE ["active", "removal_pending", "removed"];

DEFINE TABLE IF NOT EXISTS step_up_device SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE step_up_device TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE step_up_device TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS label ON TABLE step_up_device TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS keys_json ON TABLE step_up_device TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS token_digest ON TABLE step_up_device TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS state ON TABLE step_up_device TYPE string
    ASSERT $value INSIDE $step_up_device_state;
DEFINE FIELD IF NOT EXISTS removal_effective_at ON TABLE step_up_device TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS state_version ON TABLE step_up_device TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS enrolled_at ON TABLE step_up_device TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS step_up_device_user
    ON TABLE step_up_device
    FIELDS user_id, state;
