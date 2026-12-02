-- ============================================================
-- Table: operator_verification_attestation
-- Aggregate: Operator-attested KYC/KYB verification
-- Guardrail: G6 SCHEMAFULL
-- Note: One row per (kind, subject): the current testing-only operator attestation. Vendor KYC/KYB rows are never touched; withdrawal sets withdrawn_at and keeps the row. History lives in operator_verification_attestation_audit. See Services/OperatorAttestation/AGENTS.md.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $operator_verification_attestation_kind VALUE ["kyc", "kyb"];

DEFINE TABLE IF NOT EXISTS operator_verification_attestation SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE operator_verification_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS kind ON TABLE operator_verification_attestation TYPE string
    ASSERT $value INSIDE $operator_verification_attestation_kind;
DEFINE FIELD IF NOT EXISTS subject_id ON TABLE operator_verification_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS reason ON TABLE operator_verification_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS attested_by ON TABLE operator_verification_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS attested_at ON TABLE operator_verification_attestation TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE operator_verification_attestation TYPE datetime;
DEFINE FIELD IF NOT EXISTS posture ON TABLE operator_verification_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS withdrawn_at ON TABLE operator_verification_attestation TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS withdrawn_by ON TABLE operator_verification_attestation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS withdrawn_reason ON TABLE operator_verification_attestation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS version ON TABLE operator_verification_attestation TYPE int;
