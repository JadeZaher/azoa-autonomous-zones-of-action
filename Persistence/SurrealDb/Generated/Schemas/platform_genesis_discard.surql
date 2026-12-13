-- ============================================================
-- Table: platform_genesis_discard
-- Aggregate: Fungible creation
-- Guardrail: G6 SCHEMAFULL; one discard receipt per creation operation
-- ============================================================

DEFINE TABLE IF NOT EXISTS platform_genesis_discard SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE platform_genesis_discard TYPE string;
DEFINE FIELD IF NOT EXISTS operation_id ON TABLE platform_genesis_discard TYPE string;
DEFINE FIELD IF NOT EXISTS platform_token_id ON TABLE platform_genesis_discard TYPE string;
DEFINE FIELD IF NOT EXISTS actor_id ON TABLE platform_genesis_discard TYPE string;
DEFINE FIELD IF NOT EXISTS reason ON TABLE platform_genesis_discard TYPE string;
DEFINE FIELD IF NOT EXISTS request_hash ON TABLE platform_genesis_discard TYPE string;
DEFINE FIELD IF NOT EXISTS previous_definition_json ON TABLE platform_genesis_discard TYPE string;
DEFINE FIELD IF NOT EXISTS expected_version ON TABLE platform_genesis_discard TYPE int;
DEFINE FIELD IF NOT EXISTS discarded_at ON TABLE platform_genesis_discard TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS platform_genesis_discard_operation
    ON TABLE platform_genesis_discard
    FIELDS operation_id
    UNIQUE;
