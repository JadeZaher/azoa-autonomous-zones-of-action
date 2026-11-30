-- ============================================================
-- Table: commerce_credential_binding
-- Aggregate: Credential binding (spec 8.0)
-- Guardrail: G6 SCHEMAFULL; additive, no unit-rail reference
-- Note: One binding per (sub_product, environment, mode); active_claim and own_keys_account_claim are DB-computed so the unique indexes hold whatever the writer sends.
-- ============================================================

-- ── Enums ─────────────────────────────────────────────────

DEFINE PARAM IF NOT EXISTS $commerce_credential_binding_environment VALUE ["test", "live"];
DEFINE PARAM IF NOT EXISTS $commerce_credential_binding_mode VALUE ["broker", "own_keys"];
DEFINE PARAM IF NOT EXISTS $commerce_credential_binding_state VALUE ["pending_verification", "active", "draining", "retiring", "revoked"];

DEFINE TABLE IF NOT EXISTS commerce_credential_binding SCHEMAFULL;

DEFINE FIELD IF NOT EXISTS id ON TABLE commerce_credential_binding TYPE string;
DEFINE FIELD IF NOT EXISTS sub_product_id ON TABLE commerce_credential_binding TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS environment ON TABLE commerce_credential_binding TYPE string
    ASSERT $value INSIDE $commerce_credential_binding_environment;
DEFINE FIELD IF NOT EXISTS mode ON TABLE commerce_credential_binding TYPE string
    ASSERT $value INSIDE $commerce_credential_binding_mode;
DEFINE FIELD IF NOT EXISTS stripe_account_id ON TABLE commerce_credential_binding TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS state ON TABLE commerce_credential_binding TYPE string
    ASSERT $value INSIDE $commerce_credential_binding_state
    DEFAULT "pending_verification";
DEFINE FIELD IF NOT EXISTS key_refs ON TABLE commerce_credential_binding TYPE option<object> FLEXIBLE;
DEFINE FIELD IF NOT EXISTS endpoint_ids ON TABLE commerce_credential_binding TYPE option<object> FLEXIBLE;
DEFINE FIELD IF NOT EXISTS compromised ON TABLE commerce_credential_binding TYPE bool
    DEFAULT false;
DEFINE FIELD IF NOT EXISTS version ON TABLE commerce_credential_binding TYPE int
    DEFAULT 0;
DEFINE FIELD IF NOT EXISTS prev_hash ON TABLE commerce_credential_binding TYPE option<string>;
DEFINE FIELD IF NOT EXISTS hash ON TABLE commerce_credential_binding TYPE string
    ASSERT $value != NONE AND $value != "";
DEFINE FIELD IF NOT EXISTS created_at ON TABLE commerce_credential_binding TYPE datetime;
DEFINE FIELD IF NOT EXISTS updated_at ON TABLE commerce_credential_binding TYPE datetime;
DEFINE FIELD IF NOT EXISTS active_claim ON TABLE commerce_credential_binding TYPE option<string>
    VALUE IF $this.state = "active" THEN string::concat($this.sub_product_id, "|", $this.environment) ELSE NONE END;
DEFINE FIELD IF NOT EXISTS own_keys_account_claim ON TABLE commerce_credential_binding TYPE option<string>
    VALUE IF $this.mode = "own_keys" AND $this.state != "revoked" THEN string::concat($this.environment, "|", $this.stripe_account_id) ELSE NONE END;

-- ── Indexes ──────────────────────────────────────────────────

DEFINE INDEX IF NOT EXISTS commerce_binding_active
    ON TABLE commerce_credential_binding
    FIELDS active_claim
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_binding_own_keys_account
    ON TABLE commerce_credential_binding
    FIELDS own_keys_account_claim
    UNIQUE;

DEFINE INDEX IF NOT EXISTS commerce_binding_scope
    ON TABLE commerce_credential_binding
    FIELDS sub_product_id, environment, state;
