-- ============================================================
-- Table: commerce_payee
-- Aggregate: Payee per (binding, subject, kind) (spec 7.3, 7.3b)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: A partner-created payee starts invited and is paid only after the seller accepts in their own session.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_payee_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_payee_kind VALUE ["seller", "partner", "affiliate"];
DEFINE PARAM IF NOT EXISTS $commerce_payee_status VALUE ["invited", "active", "held", "suspended", "offboarded"];

DEFINE TABLE IF NOT EXISTS commerce_payee SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_payee TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_payee TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_payee TYPE string
    ASSERT $value INSIDE $commerce_payee_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_payee TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS subject ON TABLE commerce_payee TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS kind ON TABLE commerce_payee TYPE string
    ASSERT $value INSIDE $commerce_payee_kind;
DEFINE FIELD IF NOT EXISTS connected_account_id ON TABLE commerce_payee TYPE option<record<commerce_connected_account>>;
DEFINE FIELD IF NOT EXISTS status ON TABLE commerce_payee TYPE string
    ASSERT $value INSIDE $commerce_payee_status
    DEFAULT "invited";
DEFINE FIELD IF NOT EXISTS accepted_at ON TABLE commerce_payee TYPE option<datetime>;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_payee TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_payee TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_payee_binding_subject_kind
    ON TABLE commerce_payee
    FIELDS binding_id, subject, kind
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_payee_account_kind
    ON TABLE commerce_payee
    FIELDS sub_product_id, environment, kind, connected_account_id
    UNIQUE;
