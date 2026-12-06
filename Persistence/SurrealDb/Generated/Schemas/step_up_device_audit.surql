-- ============================================================
-- Table: step_up_device_audit
-- Aggregate: StepUpDeviceAudit (append-only record of device enrolment and removal and whether the member was told)
-- Guardrail: G6 SCHEMAFULL; create-only
-- Note: One row per device enrolment or removal request, with the outcome of the member notification (sent, failed, no_address, mail_disabled), because mail delivery is best-effort. Security review R4b.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $step_up_device_audit_event VALUE ["enrolled", "removal_requested"];
DEFINE PARAM IF NOT EXISTS $step_up_device_audit_notification VALUE ["sent", "failed", "no_address", "mail_disabled"];

DEFINE TABLE IF NOT EXISTS step_up_device_audit SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE step_up_device_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE step_up_device_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS device_id ON TABLE step_up_device_audit TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS event ON TABLE step_up_device_audit TYPE string
    ASSERT $value INSIDE $step_up_device_audit_event;
DEFINE FIELD IF NOT EXISTS notification ON TABLE step_up_device_audit TYPE string
    ASSERT $value INSIDE $step_up_device_audit_notification;
DEFINE FIELD IF NOT EXISTS occurred_at ON TABLE step_up_device_audit TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS step_up_device_audit_user
    ON TABLE step_up_device_audit
    FIELDS user_id, occurred_at;
