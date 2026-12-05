-- MCP connector (PR #70) added fields to three shipped oidc_* tables by editing their generated files in
-- place, which the schema job correctly refused (checksum mismatch, 2026-12-05). The shipped bytes are
-- frozen in ../CompatibilityBaselines/ and the new fields arrive here; see ../AGENTS.md §deploy-path.
-- Purely additive: no field is removed, retyped or tightened.
DEFINE FIELD OVERWRITE resource ON TABLE oidc_authorization_code TYPE option<string>;

DEFINE FIELD OVERWRITE mcp_connector ON TABLE oidc_client TYPE bool;

DEFINE FIELD OVERWRITE resource ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD OVERWRITE client_name ON TABLE oidc_pending_request TYPE option<string>;
DEFINE FIELD OVERWRITE client_host ON TABLE oidc_pending_request TYPE option<string>;

-- Old-row rule (../AGENTS.md §old-row-rule): `mcp_connector` is a required bool and existing clients
-- (registered app clients) predate it. Materialize false once; a no-op on a fresh database.
UPDATE oidc_client SET mcp_connector = false WHERE mcp_connector = NONE;
