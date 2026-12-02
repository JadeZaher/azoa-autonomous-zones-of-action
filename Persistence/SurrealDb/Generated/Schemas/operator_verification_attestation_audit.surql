-- ============================================================
-- Table: operator_verification_attestation_audit
-- Aggregate: Application-append-only operator attestation audit
-- Guardrail: The store exposes create-only evidence of every attest, withdraw and refused attempt
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $operator_verification_attestation_audit_action VALUE ["attest", "withdraw"];
DEFINE PARAM IF NOT EXISTS $operator_verification_attestation_audit_outcome VALUE ["ok", "refused"];
DEFINE PARAM IF NOT EXISTS $operator_verification_attestation_audit_kind VALUE ["kyc", "kyb"];

DEFINE TABLE IF NOT EXISTS operator_verification_attestation_audit SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE operator_verification_attestation_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS action ON TABLE operator_verification_attestation_audit TYPE string
    ASSERT $value INSIDE $operator_verification_attestation_audit_action;
DEFINE FIELD IF NOT EXISTS outcome ON TABLE operator_verification_attestation_audit TYPE string
    ASSERT $value INSIDE $operator_verification_attestation_audit_outcome;
DEFINE FIELD IF NOT EXISTS refusal_code ON TABLE operator_verification_attestation_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS kind ON TABLE operator_verification_attestation_audit TYPE string
    ASSERT $value INSIDE $operator_verification_attestation_audit_kind;
DEFINE FIELD IF NOT EXISTS subject_id ON TABLE operator_verification_attestation_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS actor ON TABLE operator_verification_attestation_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS reason ON TABLE operator_verification_attestation_audit TYPE option<string>;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE operator_verification_attestation_audit TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS posture ON TABLE operator_verification_attestation_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS occurred_at ON TABLE operator_verification_attestation_audit TYPE datetime
    DEFAULT time::now()
    READONLY;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS operator_attestation_audit_subject
    ON TABLE operator_verification_attestation_audit
    FIELDS kind, subject_id, occurred_at;
