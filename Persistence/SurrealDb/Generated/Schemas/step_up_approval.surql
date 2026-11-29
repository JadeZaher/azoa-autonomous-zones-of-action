-- ============================================================
-- Table: step_up_approval
-- Aggregate: StepUpApproval (device-signed approval of one exact action)
-- Guardrail: G6 SCHEMAFULL
-- Note: request_canonical is the exact signed byte string, persisted at creation; the node verifies against it, never a re-serialisation. state_version is the CAS token. Amounts are decimal strings of minor units (Persistence/SurrealDb/Models/AGENTS.md §amount-columns).
-- Note: subject inside request_canonical is the AZOA user id and is device-facing only; relying-party responses never carry it.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $step_up_approval_requester_kind VALUE ["client", "azoa"];
DEFINE PARAM IF NOT EXISTS $step_up_approval_status VALUE ["pending", "approved", "rejected", "expired", "consumed"];

DEFINE TABLE IF NOT EXISTS step_up_approval SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS device_id ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS requester_kind ON TABLE step_up_approval TYPE string
    ASSERT $value INSIDE $step_up_approval_requester_kind;
DEFINE FIELD IF NOT EXISTS client_id ON TABLE step_up_approval TYPE option<string>;
DEFINE FIELD IF NOT EXISTS tenant_id ON TABLE step_up_approval TYPE option<string>;
DEFINE FIELD IF NOT EXISTS action_kind ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS resource_type ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS resource_id ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE step_up_approval TYPE option<string>;
DEFINE FIELD IF NOT EXISTS currency ON TABLE step_up_approval TYPE option<string>;
DEFINE FIELD IF NOT EXISTS request_canonical ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS digest ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS status ON TABLE step_up_approval TYPE string
    ASSERT $value INSIDE $step_up_approval_status;
DEFINE FIELD IF NOT EXISTS signatures_json ON TABLE step_up_approval TYPE option<string>;
DEFINE FIELD IF NOT EXISTS idempotency_scope ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS idempotency_digest ON TABLE step_up_approval TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS issued_at ON TABLE step_up_approval TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE step_up_approval TYPE datetime;
DEFINE FIELD IF NOT EXISTS decided_at ON TABLE step_up_approval TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS consumed_at ON TABLE step_up_approval TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS state_version ON TABLE step_up_approval TYPE int
    DEFAULT 0;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS step_up_approval_idempotency
    ON TABLE step_up_approval
    FIELDS idempotency_scope, idempotency_digest
    UNIQUE;

DEFINE INDEX IF NOT EXISTS step_up_approval_device
    ON TABLE step_up_approval
    FIELDS device_id, status;
