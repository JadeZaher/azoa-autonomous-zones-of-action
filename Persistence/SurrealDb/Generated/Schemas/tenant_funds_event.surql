-- ============================================================
-- Table: tenant_funds_event
-- Aggregate: Tenant sub-balance ledger (spec 9.11)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: Signed minor units; hash chain per (sub_product, environment, source_type).
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $tenant_funds_event_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $tenant_funds_event_source_type VALUE ["card"];
DEFINE PARAM IF NOT EXISTS $tenant_funds_event_kind VALUE ["charge_pending", "charge_available", "dispute_reinstated", "dispute_fee_returned", "reversal_in", "refund_failed_return", "setoff_credit", "setoff_reversal_credit", "processor_fee", "refund", "refund_advance", "dispute_withdrawn", "dispute_fee", "transfer_out", "setoff_debit", "setoff_reversal_debit", "connect_reserve", "connect_collection", "reversal_shortfall", "tax_liability", "tax_liability_tenant", "refund_advance_repaid", "reserve_hold", "reserve_release", "rounding_residue", "operator_adjust"];

DEFINE TABLE IF NOT EXISTS tenant_funds_event SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE tenant_funds_event TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE tenant_funds_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE tenant_funds_event TYPE string
    ASSERT $value INSIDE $tenant_funds_event_environment;
DEFINE FIELD IF NOT EXISTS binding_id ON TABLE tenant_funds_event TYPE record<commerce_credential_binding>;
DEFINE FIELD IF NOT EXISTS source_type ON TABLE tenant_funds_event TYPE string
    ASSERT $value INSIDE $tenant_funds_event_source_type
    DEFAULT "card";
DEFINE FIELD IF NOT EXISTS sequence ON TABLE tenant_funds_event TYPE int
    ASSERT $value >= 1;
DEFINE FIELD IF NOT EXISTS kind ON TABLE tenant_funds_event TYPE string
    ASSERT $value INSIDE $tenant_funds_event_kind;
DEFINE FIELD IF NOT EXISTS amount_minor ON TABLE tenant_funds_event TYPE int
    ASSERT $value >= -100000000000 AND $value <= 100000000000;
DEFINE FIELD IF NOT EXISTS stripe_ref ON TABLE tenant_funds_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS prev_hash ON TABLE tenant_funds_event TYPE option<string>;
DEFINE FIELD IF NOT EXISTS hash ON TABLE tenant_funds_event TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS created_at ON TABLE tenant_funds_event TYPE datetime;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS tenant_funds_event_ref
    ON TABLE tenant_funds_event
    FIELDS sub_product_id, environment, kind, stripe_ref
    UNIQUE;

DEFINE INDEX IF NOT EXISTS tenant_funds_event_chain
    ON TABLE tenant_funds_event
    FIELDS sub_product_id, environment, source_type, sequence
    UNIQUE;
