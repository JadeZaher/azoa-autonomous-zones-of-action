-- ============================================================
-- Table: oidc_pairwise_subject
-- Aggregate: OidcPairwiseSubject (per-client subject)
-- Guardrail: G6 SCHEMAFULL
-- Note: Reverse map (client_id, sub) -> user for step-up and leave-site. Record id = SHA-256(client|user). Rotating Oidc:PairwiseSecret is a migration (version), not a config change.
-- ============================================================

DEFINE TABLE IF NOT EXISTS oidc_pairwise_subject SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE oidc_pairwise_subject TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS client_id ON TABLE oidc_pairwise_subject TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS sub ON TABLE oidc_pairwise_subject TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS user_id ON TABLE oidc_pairwise_subject TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS version ON TABLE oidc_pairwise_subject TYPE int
    DEFAULT 1;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS oidc_pairwise_subject_sub
    ON TABLE oidc_pairwise_subject
    FIELDS client_id, sub
    UNIQUE;
