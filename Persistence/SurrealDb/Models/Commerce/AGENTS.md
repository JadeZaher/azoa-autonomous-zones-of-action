# Persistence/SurrealDb/Models/Commerce — goods-rail tables (Phase 0a-i, slice s3)

Spec: `conductor/tracks/marketplace-commerce_20261128/spec.md` §9 (data model), §7.3/§7.3a/§7.3b (payees), §8.0 (binding).
Conventions: `../../CONVENTION.md`. Goldens: `../../Generated/Schemas/` (emitted, never hand-edited). Slice `commerce`.

Rules for this directory:
- Additive only: no existing table is altered. The commerce code must not reference the unit rail (`Fiat*` tables or `Services/Fiat`).
- Every row of money carries `sub_product_id`, `environment` and `binding_id` (I12, I17); money columns assert `0..100_000_000_000` minor units (`CommerceAsserts`), event/ledger amounts are signed within the same bound.
- Uniqueness lives in the database (UNIQUE indexes). A row whose indexed tuple contains NONE is outside the index (`../../AGENTS.md` §unique-index-audit): that is how partial rules are expressed.

## §binding-claims — partial uniqueness on `commerce_credential_binding`
"One active binding per (sub_product, environment)" and "one non-revoked own-keys binding per Stripe account" are conditional, which SurrealDB cannot index directly. Two columns are DB-computed (`VALUE`, re-evaluated on every write, so no writer can forget or lie): `active_claim` is `"<sub>|<env>"` only while `state = active`; `own_keys_account_claim` is `"<env>|<acct>"` only while `mode = own_keys` and `state != revoked`. Each carries a UNIQUE index. Writers never set them.
Not expressible here, left to the credential resolver (s4): an own-keys binding may not pin the broker account, and broker bindings must pin it (needs the broker holon's claim).

## §payees — `commerce_payee`
- UNIQUE `(binding_id, subject, kind)`: one payee per binding, person and role (decided key, §7.3b). A person may hold two kinds under one binding, never two `seller` payees.
- UNIQUE `(sub_product_id, environment, kind, connected_account_id)` (§9 table). It does not contradict the first: a binding switch (§8.9) re-onboards the seller on a new connected account, so the two never collide. `connected_account_id` is optional (an invited payee has no account yet); NONE falls outside this index.
- `status` defaults to `invited`; only the seller's own first-party acceptance moves it to `active` and sets `accepted_at`. Nothing defaults a payee to active; "nothing is paid to an invited payee" is service logic (s10/s9), not schema.
- `commerce_connected_account` is UNIQUE `(environment, platform_account_id, stripe_account_id)` and `(environment, platform_account_id, subject)`.

## §kinds — ledger and funds event kinds
`tenant_funds_event.kind` is the §9.11 list plus `reversal_shortfall` (a transfer reversal Stripe refused), distinct from `connect_collection`. `commerce_ledger_event.kind` also has `reversal_shortfall`. `commerce_refund.status` includes the waiting states `awaiting_funds` and `awaiting_credentials`. `payout_instruction.status` is the Glitxz machine `pending|failed -> sending -> paid|failed|voided`.

## §chains
`commerce_ledger_event` is UNIQUE per `(sub_product, environment, sequence)` and per `(…, idempotency_key)`; `tenant_funds_event` per `(…, kind, stripe_ref)` and `(…, source_type, sequence)`. The hash itself is computed and checked by services (I13), not by the schema.

## §attribution-seam
`work_id` and `attributed_payee_id` on `commerce_catalog_item` and `commerce_order_line` are nullable and read by no allocation (O30).

## Deferred (not in this slice)
`commerce_secret`, `commerce_webhook_endpoint` (own-keys, Phase 3b); `commerce_tenant`, `commerce_tenant_trust`, `commerce_tenant_role`, `sub_product_gate`, `commerce_claim`, `sub_product_audit` (0a-ii/0b); disputes, affiliate, debt reservation, auction tables (later phases). `commerce_allocation` has no uniqueness yet: the allocator's idempotency rule is not specified.
