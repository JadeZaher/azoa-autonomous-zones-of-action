-- ============================================================
-- Table: commerce_ledger_event
-- Aggregate: Payee ledger (spec 9.1)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Hash-chained per (sub_product, environment); idempotency_key makes a replay a no-op.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_ledger_event_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_ledger_event_kind VALUE ["accrued", "held", "released", "instructed", "transferred", "transfer_reversed", "refund_debit", "debt_opened", "debt_settled", "debt_written_off", "reversal_shortfall", "operator_adjust"];

DEFINE TABLE IF NOT EXISTS commerce_ledger_event SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_ledger_event TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_ledger_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_ledger_event TYPE string
    ASSERT $value INSIDE $commerce_ledger_event_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE commerce_ledger_event TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS sequence ON TABLE commerce_ledger_event TYPE int
    ASSERT $value >= 1;
DEFINE FIELD IF NOT EXISTS kind ON TABLE commerce_ledger_event TYPE string
    ASSERT $value INSIDE $commerce_ledger_event_kind;
DEFINE FIELD IF NOT EXISTS payee_id ON TABLE commerce_ledger_event TYPE option<record<commerce_payee>>;
DEFINE FIELD IF NOT EXISTS earning_id ON TABLE commerce_ledger_event TYPE option<record<commerce_earning>>;
DEFINE FIELD IF NOT EXISTS order_id ON TABLE commerce_ledger_event TYPE option<record<commerce_order>>;
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE commerce_ledger_event TYPE int
    ASSERT $value >= -100000000000 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS idempotency_key ON TABLE commerce_ledger_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS prev_hash ON TABLE commerce_ledger_event TYPE option<string>;
DEFINE FIELD IF NOT EXISTS hash ON TABLE commerce_ledger_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_ledger_event TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_ledger_event_chain
    ON TABLE commerce_ledger_event
    FIELDS sub_product_id, environment, sequence
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_ledger_event_key
    ON TABLE commerce_ledger_event
    FIELDS sub_product_id, environment, idempotency_key
    UNIQUE;
