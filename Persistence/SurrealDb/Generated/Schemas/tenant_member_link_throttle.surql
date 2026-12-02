-- ============================================================
-- Table: tenant_member_link_throttle
-- Aggregate: TenantMemberLinkThrottle
-- Guardrail: G6 SCHEMAFULL
-- Note: Compare-and-set attempt counters for link sign-in: one row per handoff and one per submitted-identifier digest. Holds keys and counts only. See Services/Auth/AGENTS.md section member-link.
-- ============================================================

DEFINE TABLE IF NOT EXISTS tenant_member_link_throttle SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE tenant_member_link_throttle TYPE string;
DEFINE FIELD IF NOT EXISTS attempts ON TABLE tenant_member_link_throttle TYPE int;
DEFINE FIELD IF NOT EXISTS window_started_at ON TABLE tenant_member_link_throttle TYPE datetime;
