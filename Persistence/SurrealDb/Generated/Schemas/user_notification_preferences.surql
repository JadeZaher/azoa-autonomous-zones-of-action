-- ============================================================
-- Table: user_notification_preferences
-- Aggregate: UserNotificationPreference (per-user email/push notification opt-ins and UTC quiet hours)
-- Guardrail: G6 SCHEMAFULL
-- Note: Id = user_id (Guid N format). Stores member opt-ins for email alerts, Web Push delivery, and optional UTC quiet hours window.
-- ============================================================

DEFINE TABLE IF NOT EXISTS user_notification_preferences SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE user_notification_preferences TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE user_notification_preferences TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS email_enabled ON TABLE user_notification_preferences TYPE bool
    DEFAULT true;
DEFINE FIELD IF NOT EXISTS web_push_enabled ON TABLE user_notification_preferences TYPE bool
    DEFAULT true;
DEFINE FIELD IF NOT EXISTS security_alerts_email ON TABLE user_notification_preferences TYPE bool
    DEFAULT true;
DEFINE FIELD IF NOT EXISTS workflow_updates_push ON TABLE user_notification_preferences TYPE bool
    DEFAULT true;
DEFINE FIELD IF NOT EXISTS quiet_hours_start_utc ON TABLE user_notification_preferences TYPE option<int>;
DEFINE FIELD IF NOT EXISTS quiet_hours_end_utc ON TABLE user_notification_preferences TYPE option<int>;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE user_notification_preferences TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS user_notification_preferences_user
    ON TABLE user_notification_preferences
    FIELDS user_id
    UNIQUE;
