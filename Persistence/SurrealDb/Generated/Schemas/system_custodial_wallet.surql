-- ============================================================
-- Table: system_custodial_wallet
-- Aggregate: SystemCustodialWallet (Persistence/SurrealDb/Models/SystemCustodialWallet.cs)
-- Guardrail: G6 SCHEMAFULL; platform-held wallet metadata, never key material
-- Note: Metadata of a wallet the platform holds. The record id equals the wallet row id (N form); the encrypted key lives only on that wallet row so key rotation rewraps it. custodian_admin_id is the admin id (D form) or legacy-operator. See Services/Custody/AGENTS.md §system-wallets.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $system_custodial_wallet_status VALUE ["active", "archived"];

DEFINE TABLE IF NOT EXISTS system_custodial_wallet SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE system_custodial_wallet TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS chain ON TABLE system_custodial_wallet TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS address ON TABLE system_custodial_wallet TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS label ON TABLE system_custodial_wallet TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS purpose ON TABLE system_custodial_wallet TYPE option<string>;
DEFINE FIELD IF NOT EXISTS status ON TABLE system_custodial_wallet TYPE string
    ASSERT $value INSIDE $system_custodial_wallet_status;
DEFINE FIELD IF NOT EXISTS custodian_admin_id ON TABLE system_custodial_wallet TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS revision ON TABLE system_custodial_wallet TYPE int
    DEFAULT 1;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE system_custodial_wallet TYPE datetime;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE system_custodial_wallet TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS system_custodial_wallet_status
    ON TABLE system_custodial_wallet
    FIELDS status;
