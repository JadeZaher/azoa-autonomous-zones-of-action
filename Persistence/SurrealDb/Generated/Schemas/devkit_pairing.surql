-- ============================================================
-- Table: devkit_pairing
-- Aggregate: Short-lived DevKit login pairing
-- Guardrail: G6 SCHEMAFULL
-- Note: One row per pairing started by a developer tool. Holds only hashes of the typed code and the PKCE challenge; the API key is minted at redeem time and never stored here. See Services/DevKit/AGENTS.md.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $devkit_pairing_preset VALUE ["author"];
DEFINE PARAM IF NOT EXISTS $devkit_pairing_status VALUE ["pending", "approved", "denied", "redeemed"];

DEFINE TABLE IF NOT EXISTS devkit_pairing SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE devkit_pairing TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_name ON TABLE devkit_pairing TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS preset ON TABLE devkit_pairing TYPE string
    ASSERT $value INSIDE $devkit_pairing_preset;
DEFINE FIELD IF NOT EXISTS user_code_hash ON TABLE devkit_pairing TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS challenge_hash ON TABLE devkit_pairing TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS status ON TABLE devkit_pairing TYPE string
    ASSERT $value INSIDE $devkit_pairing_status;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE devkit_pairing TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE devkit_pairing TYPE datetime;
DEFINE FIELD IF NOT EXISTS requester_hint ON TABLE devkit_pairing TYPE option<string>;
DEFINE FIELD IF NOT EXISTS decided_by ON TABLE devkit_pairing TYPE option<string>;
DEFINE FIELD IF NOT EXISTS decided_at ON TABLE devkit_pairing TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS last_polled_at ON TABLE devkit_pairing TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS redeemed_at ON TABLE devkit_pairing TYPE option<datetime>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS devkit_pairing_user_code
    ON TABLE devkit_pairing
    FIELDS user_code_hash
    UNIQUE;
