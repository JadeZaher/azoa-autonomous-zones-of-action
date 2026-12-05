-- ============================================================
-- Table: platform_invitation
-- Aggregate: PlatformInvitation (Persistence/SurrealDb/Models/PlatformInvitation.cs)
-- Guardrail: G6 SCHEMAFULL; single-use operator invitation
-- Note: Operator-issued onboarding invitation (dapp-builder or node-admin). Only the v1 digest of the 256-bit token is stored. pending -> accepted is a CAS committed in the same transaction as the account it creates; pending|accepted -> revoked never deletes the account. Expiry is read-time. See Services/PlatformInvitations/AGENTS.md.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $platform_invitation_kind VALUE ["dapp-builder", "node-admin"];
DEFINE PARAM IF NOT EXISTS $platform_invitation_status VALUE ["pending", "accepted", "revoked"];

DEFINE TABLE IF NOT EXISTS platform_invitation SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE platform_invitation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS kind ON TABLE platform_invitation TYPE string
    ASSERT $value INSIDE $platform_invitation_kind;
DEFINE FIELD IF NOT EXISTS token_hash ON TABLE platform_invitation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS email ON TABLE platform_invitation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS display_name ON TABLE platform_invitation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS node_admin_role ON TABLE platform_invitation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS verified ON TABLE platform_invitation TYPE bool;
DEFINE FIELD IF NOT EXISTS note ON TABLE platform_invitation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS status ON TABLE platform_invitation TYPE string
    ASSERT $value INSIDE $platform_invitation_status;
DEFINE FIELD IF NOT EXISTS created_by ON TABLE platform_invitation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS created_at ON TABLE platform_invitation TYPE datetime;
DEFINE FIELD IF NOT EXISTS expires_at ON TABLE platform_invitation TYPE datetime;
DEFINE FIELD IF NOT EXISTS accepted_at ON TABLE platform_invitation TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS accepted_by_user_id ON TABLE platform_invitation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS revoked_at ON TABLE platform_invitation TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS revoked_by ON TABLE platform_invitation TYPE option<string>;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS platform_invitation_token_hash
    ON TABLE platform_invitation
    FIELDS token_hash
    UNIQUE;

DEFINE INDEX IF NOT EXISTS platform_invitation_status
    ON TABLE platform_invitation
    FIELDS status;
