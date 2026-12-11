-- ============================================================
-- Table: push_subscription
-- Aggregate: PushSubscriptionRecord (per-user browser Web Push subscriptions)
-- Guardrail: G6 SCHEMAFULL
-- Note: Id = first 32 hex of SHA-256(user_id|endpoint). Upserted per user+endpoint and deleted on 404/410 push feedback or user revoke.
-- ============================================================

DEFINE TABLE IF NOT EXISTS push_subscription SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE push_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE push_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS endpoint ON TABLE push_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS p256dh ON TABLE push_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS auth ON TABLE push_subscription TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_agent ON TABLE push_subscription TYPE option<string>;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE push_subscription TYPE datetime;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE push_subscription TYPE datetime;
DEFINE FIELD IF NOT EXISTS last_success_at ON TABLE push_subscription TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS last_failure_at ON TABLE push_subscription TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS failure_count ON TABLE push_subscription TYPE int
    DEFAULT 0;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS push_subscription_user
    ON TABLE push_subscription
    FIELDS user_id;
