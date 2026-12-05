-- ============================================================
-- Table: platform_invite_attestation
-- Aggregate: PlatformInviteAttestation (Persistence/SurrealDb/Models/PlatformInviteAttestation.cs)
-- Guardrail: G6 SCHEMAFULL; invite-granted identity verification
-- Note: One row per user: identity verification granted by a verified dapp-builder invitation, attested by the inviting operator. Honoured by KycGateService in every posture, never over an AML hold or a vendor REJECTED verdict. Created in the account-creation transaction; revoke sets revoked_at. Grants and revokes are chained in node_admin_audit. See Services/PlatformInvitations/AGENTS.md.
-- ============================================================

DEFINE TABLE IF NOT EXISTS platform_invite_attestation SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE platform_invite_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS invitation_id ON TABLE platform_invite_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS attested_by ON TABLE platform_invite_attestation TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS attested_at ON TABLE platform_invite_attestation TYPE datetime;
DEFINE FIELD IF NOT EXISTS revoked_at ON TABLE platform_invite_attestation TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS revoked_by ON TABLE platform_invite_attestation TYPE option<string>;
DEFINE FIELD IF NOT EXISTS grants_verification ON TABLE platform_invite_attestation TYPE bool;
DEFINE FIELD IF NOT EXISTS awaiting_email_proof ON TABLE platform_invite_attestation TYPE bool;
