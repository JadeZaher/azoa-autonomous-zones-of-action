---
type: implementation-plan
track_id: marketplace-commerce_20261128
revision: 5.1
spec_revision: 5.1
---

# Plan: Marketplace commerce (two credential modes: Escherbridge broker or own keys)

Every phase ships behind switches that default off, in Stripe **test** mode on the Escherbridge account until
Phase 9. Each phase ends with one integrated sweep, `/security-review`, the named extra review, a one-line
verdict in the ledger, then the gate. Flow tests use real SurrealDB and the fake Stripe fixture on main
(`tests/AZOA.WebAPI.Tests/Fiat/FakeStripe/**`, #20), extended with a **shared-account** mode: one balance,
both rails' objects, foreign objects, balance transactions, account and Connect endpoints. Concurrency tests
provoke real write conflicts.

**Dependencies.** On main: fake Stripe, tenant-authority resolver, write-conflict retry, value-pattern
redaction (#20). Pending: `feat/oidc-provider` (`IStepUpGuard`, `tenant_membership`, JCS/SHA3-256 vectors) —
blocks 0b and live Phase 3. *(Rev 5: `feat/oidc-provider` appears merged as #23 "Sign-in provider (OIDC) and step-up approvals" (`74399acf`); the Phase 0b author confirms `IStepUpGuard` and `tenant_membership` on main before starting.)* Owner actions: switch the **test** Escherbridge account to manual payouts now and
the live one at GC2 (O21); restrict Dashboard charge/refund access to the owner with two-factor (O25, GC1);
complete the Connect platform profile and get Stripe support to confirm the account is enabled as a Connect
platform (GC1); seller-agreement set-off clauses before O22's switch; written confirmation that the brands are
divisions of Escherbridge, LLC (O23, GC5); counsel's broker review (GC5). Own-keys mode (O27): Stripe support +
counsel on third-party operation (GC0) before any own-keys tenant goes live; a tenant sandbox account with two
restricted keys for Phase 3b tests (not a blocker: the fake Stripe fixture covers a second account).

## Workflow for this track (rev 5, owner 2026-11-30)

- **Lanes merge their own PRs** (`gh pr merge --squash`, branch kept) once their single end sweep is green and
  the phase's reviews have a recorded verdict. End-to-end QA is the gate, not a held merge.
- **Per-phase e2e QA step.** After a phase's lanes merge, a QA lane runs the phase's flows end to end against
  the deployed test environment (fake or test-mode Stripe only), including the ArdaNova flows named in spec
  §21.4, and records PASS/FAIL in the review ledger. A FAIL reopens the phase.
- **Keep ArdaNova in step (spec §21.4).** Every phase's exit criteria include updating ArdaNova's mirror track
  (`Escherbridge/Ardanova` `conductor/tracks/gated-commerce-and-azoa-settlement/`) and running ArdaNova's
  affected flows against the phase.

## Phase table (the only source of sizes; headings below repeat these numbers)

| Phase | Scope | Days |
|---|---|---|
| 0a-i | Thin money slice: adapters to `Providers/Stripe`, gateway extensions, account + Connect endpoints, foreign quarantine, `IStripeObjectOwnership` + unit reversal handler change, one sub-product registered by a minimal operator command, order -> earning -> held -> released -> paid out -> refunded, sub-balance with the full kind list, the one send formula with the unit-liability ceiling, node key checks and breaker, rotation runbook, **credential resolver seam + `commerce_credential_binding` row (broker implementation only), `binding_id` and `stripe_account_id` on every money row and key**; *rev 5:* broker bindings for Aevani **and ArdaNova** (O33), payee keys + seller-only link delivery (O37, spec §7.3b), the `GET` payout-account status fix F-R5-1, reference-behaviour tests from the removed partner code (O32, spec §3.4) | 16 |
| 0a-ii | Sub-product holon abstraction: `CommerceHolonTypes` + registry rows, `CommerceHolonStoreGuard` (store decorator) + overlay mirror, `SubProductCommands`, `sub_product_state` / `sub_product_gate` CAS rows, claim rows, audit chain, lifecycle machine, projection writer + reconciler, per-surface guard tests | 8 |
| 0b | Roles and real step-up, operator actions, delegation hooks, second sub-product created as data, shared payee, per-product views | 6 |
| 1 | Multi-seller, shipping, tax (marketplace withholding), policy versions, rounding, descriptor + receipt per product | 7 |
| 2 | Disputes, fees, debt reservation, negative sub-balance -> freeze, shared-payee loss attribution | 11 |
| 3 | Batches at scale, `account_send_slot` (the broker account's row is the former `node_send_slot`), `IUnitRailPublishedLiability`, balance-transaction reconciliation, bounded `broker.withdraw`, refund advance, cross-product set-off with reversal | 14 |
| 3b | **Own-keys mode (O27):** `CommerceSecretProtector` + KEK, two-key registration with account pin and global uniqueness, rotation, idle-key health check, partner circuit breaker, tenant-created endpoints + routing, per-account send check and reconciliation, per-tenant payees, mode switch with drain, sentinel extension | 13 |
| 4 | Affiliates | 6 |
| 5 | Storefront API, partner hosts, SDK | 6 |
| 6 | Glitxz single-bidder auctions | 16 |
| 7 | Glitxz resale royalties; attribution seam check (POD removed, O30) | 2 |
| 8 | Glitxz migration to Escherbridge | 5 |
| 9 | Real money: gates, broker review, drill; own-keys GC0/GC1'/GC5' and a second drill on a tenant account | 6 |
| **Total** | | **116** |

History: rev 2 was 90; the first rev 3 commit said 87, then 91. The rev 3 review showed Phase 0a at 20-24 days
once the coexistence fix, the single send formula and the store-layer guard are counted; it is now 22 across
0a-i and 0a-ii. Phase 3 gains 1 for set-off reversal (O24) and the refund advance (O26).
Rev 4 (O27): +1 in 0a-i (the seam), +13 for Phase 3b, +1 in Phase 9 = 117; then O30 takes POD out of Phase 7 (4 -> 2) = **115**. The 13 is revision 2's BYO design
sized again against rev 3: KEK + protector 2; registration, pin, uniqueness, rotation 2.5; tenant endpoints and
routing 2; circuit breaker + idle-key probe 1; per-account send check and reconciliation 2; per-tenant payees
and uniqueness change 1; mode switch with drain and pinned tail 1.5; sentinel and isolation property test 1.
Rev 5 (O31-O38): +1 in 0a-i (0.5 for F-R5-1 with its SDK note; 0.5 for payee keys and seller-only link delivery, the ArdaNova binding and the reference-behaviour tests) = **116**. O34 removes nothing from 3b (no per-payment cut was sized). Phase 8 keeps 5 days under assumption A5-3 (spec §22).
Not included: the Stripe App fallback (follow-on `commerce-stripe-app-auth`, roughly 8-10 days, only if GC0
says no).

**Why own-keys lands in Phase 3b.** It needs 0b (owner step-up to bind keys), Phase 2 (disputes, freezes,
integrity reconciler; the partner circuit reuses them) and Phase 3 (the send check and balance-transaction
reconciliation, which 3b generalises from one account to many). Placing it earlier would build the per-account
treasury check before the single-account one exists. Phases 4-9 do not depend on it, so 3b can run in parallel
with 4 and 5 once Phase 3 merges. The seam in 0a-i is what keeps it from being a retrofit: every money row
already carries `binding_id`, every call already goes through the resolver, and 3b adds one resolver
implementation and new tables without touching a call site.

## Phase 0a-i — Thin money slice · ~16 days
Tasks
- [ ] Move shared adapters + creation fence to `Providers/Stripe/**`: *rev 5.1 (C1)* a **directory-only move**, namespace
  `AZOA.WebAPI.Providers.Fiat` kept; the namespace rename to `AZOA.WebAPI.Providers.Stripe` and the `using`
  additions in every consumer file happen once, in the join slice s8. (2)
- [ ] Gateway extensions: Checkout and PI with `payment_method_types=[card]`, metadata, `transfer_group`,
  `statement_descriptor_suffix`, automatic tax; transfers with group/metadata; balance and balance
  transactions; events; refund status. Fake Stripe shared-account scenarios. (3)
- [x] **GC0 question (broker-model confirmation recorded 2026-12-31), no engineering (0 days):**
  - *Broker-model confirmation (2026-12-31):* Escherbridge, LLC operates its own Stripe platform account directly as broker/MoR for all current first-party partners (Aevani, Glitxz, ArdaNova, AZOA). Live commerce keys (`Commerce__Stripe__live__*`) are active on `azoa-api`. Own-keys third-party operation (GC0) does not block broker-mode operation.
  - *Remaining own-keys gate:* before Phase 3b / any separate-legal-entity own-keys binding goes live, Stripe support and counsel must confirm whether a third party (AZOA) may operate a partner's account, including Connect transfers, with partner-created restricted keys. A "no" invalidates roughly 4-5 of Phase 3b's 13 days (registration and key custody move to the Stripe App path).
  **Phase 3b does not start before the own-keys third-party answer is recorded.**
- [ ] Credential seam (O27): `ICommerceCredentialResolver`, `CommerceStripeContext`, `commerce_credential_binding`
  (mode `broker` implemented; `own_keys` refused as not yet available), `binding_id` on every money row,
  `stripe_account_id` in every Stripe-id key and in the inbox key; architecture test: no `Commerce:Stripe:*` read
  and no `StripeCredentials` construction outside the resolver. (1)
- [ ] Node config `Commerce:Stripe:{env}:*` (restricted key, account + Connect endpoint secrets); prefix
  check at boot and on resolve; revoked-key breaker; idle-key probe; RUNBOOK §commerce-keys rotation runbook;
  record the account's existing endpoint topology. (1.5)
- [ ] Account + Connect endpoints: verify, wrong-mode ignore, re-fetch, ownership by own row (I16),
  quarantine. (1.5)
- [ ] `IStripeObjectOwnership` (neutral) implemented by commerce; `FiatReversalEventHandler` returns
  `Ignored` for goods-owned refunds/disputes. (1)
- [ ] Minimal models: sub-product state row, policy, catalog, connected account, payee, order/lines,
  payment claim/payment, allocation, earning, ledger events, refund, batch/part/instruction,
  `tenant_funds(_event)` with the full kind list, `account_send_slot` (broker row), `stripe_foreign_object`, webhook event. (2)
- [ ] Order + Checkout; `paid` assertions; allocation; `accrued`; sub-balance postings incl.
  `processor_fee`; release worker; reader. (2)
- [ ] Batch of one via `ICommerceApproval` stub (JCS/SHA3-256); the one node formula with
  `Commerce:UnitLiabilityCeilingMinor` (unset = refuse); find-first. Full refund against available. (1)
- [ ] *Rev 5 (O32, spec §3.4):* payout instruction states carry the Glitxz machine (`pending|failed -> sending ->
  paid|failed|voided`, claim before the Stripe call, ambiguous = stays `sending` until find-first); release
  blocked by an open refund; payee eligibility applies Aevani's readiness rule (US, `transfers` active,
  `currently_due` empty, no `disabled_reason`). (inside the 2 + 1 above)
- [ ] *Rev 5 (O37, spec §7.3b):* `commerce_payee` unique `(binding_id, subject, kind)`; connected account
  created with the Stripe-managed shape (O36); Account Link delivered only to the seller's first-party
  session, never in a partner response; broker bindings for Aevani and ArdaNova (O33). (0.5)
- [ ] *Rev 5 (F-R5-1):* `GET /api/fiat/payouts/{userId}/account` returns only the readiness projection to a
  tenant-consented caller; SDK note in `sdk/azoa-wallet/src/money/AGENTS.md`; ArdaNova work item AN-1
  (spec §21) scheduled before deploy. (0.5)
Flow tests: happy path with payee and sub-balance values at each step, every row carrying the binding id;
a sub-product with no binding cannot open Checkout; a **fake second binding** (own-keys shape, second fake
Stripe account, test-only resolver) resolves through the same seam, its calls carry the second account's key
and pass the account-pin check, and a node command resolves the node account context; crash after transfer create -> one
transfer; test event on live endpoint ignored; every goods event type on the **unit** endpoint changes no
unit-rail row; a Dashboard refund on a **unit** charge still lands `Unmatched`; a Dashboard Checkout Session
with a real unit intent id in `client_reference_id` is handled by the unit rail only; Dashboard charge
quarantined; ceiling unset -> send refused; wrong-prefix key refuses boot; leak sentinel across sinks.
*Rev 5:* a Stripe timeout on transfer create leaves the instruction `sending` and find-first settles it (never
`failed`); release refused while a refund is open; a payee whose account has `currently_due` items or a
`disabled_reason` is not eligible; a partner's API call to invite a seller returns no Account Link URL; an
ArdaNova-bound order completes the slice on the same broker account with suffix `ARDANOVA`; a refund after
payout whose transfer reversal the fake refuses (empty connected balance) posts the gap as `reversal_shortfall` and seller debt; a
tenant-consented `GET .../account` gets only the readiness projection while the first-party caller gets the
full status, and `POST .../account` from a tenant still returns 403 `account_holder_required`.
*Rev 5.1:* the tenant projection is exactly `{available, accountOpened, readyToReceive, statusMessage}` (no
details-submitted flag, requirement count, setup URL or expiry); an `invited` payee receives no allocation and no
transfer; a partner-created payee aimed at a seller's existing connected account stays `invited` until the seller
accepts in a first-party session; a refused reversal posts `reversal_shortfall` and holds the payee only in the
causing sub-product; an order line with `item_class` other than `goods` is refused on a broker binding
(`counsel_approval_required`).
Review: security + `/code-review high`. Gate: PASS; owner sees the run in the Escherbridge test dashboard with
the `AEVANI` suffix. Partition: P0a-i (slice table below).
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

### Phase 0a-i slices (mirror of `metadata.json` → `partitions`, recomputed at `7eeb8ab5` in rev 5.1; no code differs from `df9a15c2`)

Waves come from `depends_on`. Each slice ships an `Add*` registration in its own directory; only the join
edits `Program.cs` registrations. `T/` = `tests/AZOA.WebAPI.Tests/`.

| Slice | Owns | Reads only | Wave | Tier | Flow tests it adds |
|---|---|---|---|---|---|
| s1 Stripe move | `Providers/Stripe/` (not `Commerce/`, `Ownership/`): only the five moved files (`StripeGateway.cs`, `StripeConnectGateway.cs`, `StripeTransferReversal.cs`, `IStripeRefundGateway.cs`, `FiatHostedCreation.cs`, from `Providers/Fiat/`) and a new `Providers/Stripe/AGENTS.md`. **Directory-only: namespace stays `AZOA.WebAPI.Providers.Fiat`; edits nothing else** | all | 1 | sonnet | none; existing Fiat suite green unchanged |
| s3 Models | `Persistence/SurrealDb/Models/Commerce/`; new `Generated/Schemas/*.surql` for commerce tables; commerce flowchart; `T/Commerce/Persistence/` | CONVENTION.md, spec §9 | 1 | sonnet | each unique constraint refuses a duplicate on real SurrealDB |
| s7 F-R5-1 | `Controllers/FiatPayoutController.cs`; `sdk/azoa-wallet/src/money/`; `T/Fiat/PayoutAccountTenantScopeTests.cs`. **Exit: must not merge until ArdaNova AN-1 is deployed, with the deploy evidence recorded** (gate entry in metadata) | `PayoutAccountService.cs` | 1 | sonnet | tenant GET gets `{available, accountOpened, readyToReceive, statusMessage}` only, first-party full; tenant POST still 403 |
| s2 Gateway + fake | `Providers/Stripe/Commerce/`; `T/Fiat/FakeStripe/`; `T/Commerce/Harness/` | `Providers/Stripe/**` | 2 | sonnet | shared-account balance; reversal refused on empty balance; timeout reported ambiguous |
| s4 Credential seam | `Services/Commerce/Credentials/`; `T/Commerce/Credentials/`; `T/Architecture/CommerceCredentialSeamTests.cs`; RUNBOOK commerce-keys | models, `Providers/Stripe/**` | 2 | **opus** (the seam every later phase plugs into) | second fake binding resolves with its own key + pin; wrong prefix refuses boot; revoked/draining rules; seam architecture test |
| s5 Ownership | `Providers/Stripe/Ownership/`; `Services/Fiat/Reversal/FiatReversalEventHandler.cs`; `Services/Commerce/Ownership/`; `T/Commerce/Coexistence/` | models | 2 | sonnet | goods events change no unit row; unit Dashboard refund still `Unmatched`; unit intent id handled by unit rail |
| s6 Webhooks | `Controllers/CommerceWebhookController.cs`; `Services/Commerce/Webhooks/`; `T/Commerce/Webhooks/` | Credentials, Ownership, Stripe | 3 | sonnet | duplicate no-op; test event on live ignored; Dashboard charge quarantined |
| s10 Payees | `Services/Commerce/Payees/`; `T/Commerce/Payees/` | Credentials, `Providers/Stripe/Commerce/` | 3 | sonnet | partner invite has no link URL; Aevani readiness table test; `invited` payee gets no allocation or transfer; partner cannot attach a payee to an existing connected account without the seller's first-party acceptance |
| s9 Money | `Controllers/CommerceController.cs`; `Services/Commerce/{Registration,Orders,Ledger,Funds,Payouts,Refunds}/`; `T/Commerce/Money/` | Credentials, Payees, Ownership, Stripe | 4 | sonnet | happy path with values and `binding_id`; ArdaNova order; no binding refused; crash/timeout -> one transfer; refund hold; refused reversal -> `reversal_shortfall` + debt, hold only in the causing sub-product; non-`goods` item refused on broker; ceiling unset |
| s8 Join | **the namespace rename `Providers.Fiat` -> `Providers.Stripe` and `using` additions in all 48 consumer files + the five moved files (list in metadata)**; `Program.cs` registrations; `Services/Commerce/AGENTS.md`; `T/Architecture/Inventories/`, `GateInventory.cs`, `CommerceRailSeparationTests.cs`; empty `Commerce:Stripe` slots in appsettings | all | join | sonnet | rail-separation architecture test; leak sentinel; one sweep, reviews, self-merge, then the e2e QA lane incl. ArdaNova. The ArdaNova cash-out e2e check also runs right after s7 deploys (not only here) |

Serialized overlaps (not collisions; none within a wave): s1 then s8 on the five moved files; s5 then s8 on
`FiatReversalEventHandler.cs`; s2 then s8 on `FakeStripe/` (`FakeStripeClientExtensions.cs` and the six files already
listed); s7 then s8 on `FiatPayoutController.cs`; s8 alone on `Program.cs` and every other consumer file. New
slices written before the join (s2, s4, s5, s6, s9, s10) reference the moved types through the old namespace; s8
flips their `using` lines too. Single verification: the join's sweep, then the phase e2e QA.
Wave check (rev 5.1): wave 1 s1/s3/s7, wave 2 s2/s4/s5, wave 3 s6/s10, wave 4 s9 each own disjoint paths.

## Phase 0a-ii — Sub-product holon abstraction · ~8 days
Tasks: `CommerceHolonTypes` + registry rows; `CommerceHolonStoreGuard` decorator on `IHolonStore` keyed on
the `Commerce` prefix with a `SubProductCommands` write token; mirror in `ActionLocalHolonOverlay.Check`;
`SubProductCommands`; `sub_product_state` (incl. identity tenant, capabilities, switches) and
`sub_product_gate` CAS rows; `commerce_claim`; `sub_product_audit` chain; lifecycle machine; projection writer,
read composer, projection reconciler; migrate 0a-i's minimal registration onto it.
Flow tests (one per write surface, all refused without the token): `/api/holons` create, update, interact,
move, clone, delete; workflow mutation plan; `ActionNftHolonLinkService`; MCP `ActionAuthorTool`; bundle
deploy via `DeploymentService`; direct store callers (`AllocationManager`, `DappCompositionManager`,
`UserNFTService`, `WalletManager`); type deactivated in the registry -> still refused. Two concurrent
lifecycle transitions with a provoked conflict -> one wins. Architecture tests: no `IHolon.Metadata` reads in
`Services/Commerce/**` outside the projection writer and read composer; no product names or id literals.
Review: security + `/code-review high`. Gate: PASS. Partition: P0a-ii.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 0b — Roles, operator actions, second sub-product · ~6 days
Tasks: `tenant_membership` roles and `IStepUpGuard` replacing the stub; operator actions with Escherbridge
operator step-up; acting-authority seam; never-alone table; delegation hooks; Glitxz registered **as data**;
one seller on both sub-products (one broker-level payee); per-product views that hide account-level hold
causes and the peer list.
Flow tests: tenant API key refused on every never-alone action; owner-only user cannot approve; delegate
cumulative cap; Glitxz completes the slice with no deploy or code change; Aevani's view of a shared seller
shows no Glitxz holds or membership.
Review: security + `/code-review high`. Gate: PASS. Partition: P0b.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 1 — Multi-seller, tax, policy, presentation · ~7 days
Tasks: per-seller allocation; shipping; tax per marketplace guide (transfers exclude the Session's tax total;
tax to Escherbridge's liability); policy versions; rounding with `rounding_residue`; per-product receipts naming
Escherbridge, LLC; suffix validation (≤ 10 characters for prefix `ESCHERBRID`).
Flow tests: two-seller split; policy v2 leaves v1; Dashboard partial refund blocks release; tax never in a
sub-balance or transfer; rounding property test.
Review: security + `/code-review high`. Gate: PASS. Partition: P1.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 2 — Disputes and isolation · ~11 days
Tasks: sellers own the dispute (O18); fee kinds; reservation protocol; write-off; integrity reconciler;
negative sub-balance -> freeze -> debt to Escherbridge; shared-payee loss attribution with `reversal_shortfall`
(refused reversals; hold only in the causing sub-product, widening needs operator review, other partners see only
that a hold exists and originates elsewhere) and `connect_reserve` / `connect_collection` (Stripe-collected).
Flow tests: A's dispute spike freezes A while B's batch still sends and B's sub-balance is unchanged; shared
payee negative -> loss attributed to the causing sub-product; property test (200 seeds, two sub-products, one
balance).
Review: security + `/code-review high` + critic on debt and isolation. Gate: property test green. Partition: P2.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 3 — Scale, treasury, set-off · ~14 days
Tasks: deterministic parts; `account_send_slot` (per Stripe account); `IUnitRailPublishedLiability` (unit rail implements; replaces
the ceiling); balance-transaction reconciliation mapping each transaction to one owner (unmapped = mismatch;
freeze rule); `broker.withdraw` bounded by the formula; refund advance (O26) with cap and `awaiting_funds`;
cross-product set-off (lines in B's signed digest, A notified) with reversal (O24) and write-off race CAS,
behind `broker.cross_product_setoff` (off).
Flow tests: A's batch beyond A's cleared funds refused while Stripe would allow it; an unmapped balance
transaction freezes goods sends until attributed; withdrawal above Escherbridge's share refused; refund with A's
money pending -> advanced under cap, waits above it; set-off, reversal and write-off race tests (spec §9.12).
Review: security + `/code-review high`. Gate: PASS (and `IStepUpGuard` merged for live). Partition: P3.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 3b — Own-keys mode · ~13 days
Tasks: `CommerceSecretProtector` + `IKeyWrapper` with the sealed-variable KEK, `commerce_secret` rows, KEK
rotation worker; registration command (owner step-up): refuse `sk_`, prefix check, `GET /v1/account` with both
keys, pin, global unique `(environment, stripe_account_id)` across both modes, business-profile check by the
operator, capability probe, Connect-platform attestation; key rotation (N+1 must match the pin); daily health
check (idle-key limitation blocks sends); `commerce_webhook_endpoint` rows and the
`/api/commerce/webhooks/stripe/t/{endpointId}` route (404/500 rules, per-endpoint secret, binding attribution,
`rejected_cross_tenant`); partner circuit breaker; `account_send_slot` and the per-account send check;
per-account reconciliation with foreign transactions; payees as connected accounts of the tenant account
(uniqueness widened); mode switch (drain precondition, CAS pair, pinned tail); offboarding of a binding.
Flow tests: an own-keys tenant completes the Phase 0a slice on a second fake Stripe account with no change to
order, refund or payout code; registering the Escherbridge account id as own-keys refuses; a second tenant
registering the same account refuses; key N+1 for another account refuses; ciphertext copied to another
binding fails to decrypt; an event on tenant A's endpoint naming tenant B's connected account is
`rejected_cross_tenant`; idle-key limit blocks sends but not refunds; partner balance short of the goods sub-balance ->
partner circuit opens, node circuit stays closed, broker partners still send; with foreign revenue present, a
partner payout of money owed to payees is **not** caught by the balance check (documented limitation, spec
§9.11) while a payout-schedule change back to automatic is; a Dashboard refund on an AZOA charge posts to the
sub-balance; a tail refund after a switch resolves from the old binding via its parent row; the first 401 on a
draining binding alerts; switch refused while a payable is
open; after a switch, a refund on an old order goes to the old account; leak sentinel across sinks; isolation
property test (200 seeds, one broker and one own-keys tenant).
Review: `/security-review` (secrets: non-negotiable) + `/code-review high` + critic on the switch. Gate: PASS;
own-keys live additionally needs GC0. Partition: P3b.
Exit criterion (GC5, spec §15): the broker refusal still holds (an own-keys sale is charged on the tenant's account, whose regulatory position is GC5'); the 3b flows add no broker path for securities-like items.
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 4 — Affiliates · ~6 days
As revision 2. Partition: P4.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 5 — Storefront API, partner hosts, SDK · ~6 days
As revision 2. Partition: P5.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 6 — Glitxz single-bidder auctions · ~16 days
As revision 2; holds carry the `GLITXZ` suffix and goods metadata, captured holds post to Glitxz's
sub-balance, Tax Calculation API with AZOA-managed tax transactions. Partition: P6.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 7 — Glitxz resale royalties · ~2 days
O30: Shopify handles print on demand. **Removed:** the POD order path and the artist + platform POD split
(revision 2 Phase 7, ~2 days). **Deferred:** product -> work -> artist attribution, to follow-on
`commerce-work-attribution`; trigger: the first product whose revenue must be attributed to an artist.
**Seam (lands in Phase 0a-i/1 with the models, no extra days):** nullable `work_id` and `attributed_payee_id`
on catalog items and order lines, frozen at order time and read by no allocation; `royalty` party already in
the enum.
Tasks: Glitxz-only `royalty` allocation on a later lot of the same work (lot -> `CommerceWork` -> artist
payee); architecture test that no allocation code reads the attribution columns.
Flow tests: resale credits the artist royalty; a non-Glitxz partner gets no royalty; an order line with
attribution set allocates exactly as one without it.
Review: security + `/code-review high`. Gate: PASS. Partition: P7.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 8 — Glitxz migration to Escherbridge · ~5 days
New lots on Escherbridge; legacy lots finish on the legacy path; artists re-onboard (Express/embedded
dashboard). Gate: a legacy lot completes untouched. Partition: P8.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Phase 9 — Real money · ~6 days + drill
Estimate kept at 6 after review: no partner is planned to launch in own-keys mode (first-party partners
default to broker), so Phase 9 runs **one** reference own-keys drill on a test partner's live account. Each
later own-keys partner's GC0/GC1'/GC5' and $1 drill (about 0.5 day each) is part of that partner's go-live,
not this track's total.
GC1-GC5 (and, per own-keys tenant, GC0, GC1', GC5' with a $1 drill on that tenant's account); live drill ($1 per product with its suffix -> refund; $1 payout; one Glitxz hold released); RUNBOOK
and `docs/FIAT-RAIL.md` (shared account, four endpoints, ownership interface). Review: security +
`/codex:rescue`. Gate: owner flips live switches personally. Partition: P9.
Exit criterion (GC5, spec §15): no securities-like, token, share, ICO-like or crowdfunding sale is charged through broker mode without counsel approval recorded; until then refused at the commerce API for broker bindings (`counsel_approval_required`).
E2E QA: QA lane runs this phase's flows and ArdaNova's affected flows end to end after merge (spec §21.4); verdict in the ledger.

## Open questions for the owner

Decided 2026-11-28: O20-O26. Decided 2026-11-29: O27 (two credential modes, both in this track), O28 (partners = sub-products), O29
(seller model), O30 (POD to Shopify; attribution deferred). Open, each
changes the design and cannot be decided from the files:

Rev 5 (2026-11-30): **Q1, Q2 and Q3 are closed** by O31 (separate entity must use own-keys; broker
refused for it), O34 (invoice for metered usage; no per-payment cut) and O34 (own-keys needs no Connect
platform; multi-seller own-keys still needs the attestation). The table is kept for history. **Rev 5.1: one owner decision awaits confirmation: Q4 below.**

| # | Question | Recommended default | Cost of reversing |
|---|---|---|---|
| Q1 | May a **separate legal entity** (an outside venture) use **broker mode**, with Escherbridge as its MoR? O27 says "everything" should be able to use the Escherbridge account, which reads as yes; O23 and spec §17 assume broker partners are Escherbridge's own divisions. **Yes:** Escherbridge is MoR for another company's sales; it carries that company's chargebacks, the sales aggregate into Escherbridge's tax nexus, its 1099 duties cover that company's sellers, and the payment-facilitator flag sharpens (flags, not legal advice). **No:** outside ventures use own-keys only and stay their own MoR | **Until the owner answers, the spec does "no"**, behind node switch `broker.allow_external_entities = false`. Recommended answer: no until counsel reviews the first such entity, then yes per entity | Low before any outside venture is live on the broker (flip the switch after counsel). High after: a venture already on the broker must drain and re-onboard its payees to move (spec §8.9) |
| Q2 | How is Escherbridge paid by an **own-keys** tenant? In broker mode the platform fee is an allocation on Escherbridge's own balance; on a tenant account that money is the tenant's, and SC&T on a separate account gives Escherbridge no application fee | **Invoice outside the ledger** (monthly, from AZOA's statement of the tenant's volume); the tenant policy's platform party is the tenant itself | Medium: an in-Stripe fee later would make the tenant account a connected account of Escherbridge, a different design rather than a parameter |
| Q3 | Must an own-keys tenant's account be a **Connect platform**, or may a single-merchant tenant (no third-party sellers) use own-keys with no payees? | **Allow both:** multi-seller own-keys requires Connect platform attestation; single-merchant own-keys has payees disabled and no transfers | Low: a capability flag on the binding; adding the Connect requirement later only refuses new payees |
| Q4 | *(open, proposed decision O35a, spec §2)* Key-compromise rule for O35's automatic resume of `awaiting_credentials` refunds. | **Before resuming ANY such refund AZOA checks Stripe for an existing refund on that payment and reconciles. Key revocation records a reason, `rotated` or `leaked`, defaulting to `leaked` unless the operator says otherwise; for `leaked`, resume also needs operator acknowledgement of the reconciled list.** Until the owner confirms or changes this, the spec does exactly this | Low: a reason column and a gate on resume; relaxing it later is a config change |

## What is deliberately not in this track

- ~~Bring your own Stripe account (`commerce-byo-stripe-account`)~~: now own-keys mode, Phase 3b (O27).
- Stripe App authentication for own-keys (`commerce-stripe-app-auth`): only if GC0 says no or a tenant refuses
  to paste keys.
- Print on demand (Shopify, O30); product -> work -> artist attribution (`commerce-work-attribution`).
- Group bids, notary record, POD owner share, memberships, delegated admin beyond the seam (spec §18).
- Custody, non-USD, non-card payment methods, tax computation/filing, clawback invoices, embedded Checkout,
  buyer KYC, extended/incremental authorisation, Stripe funds segregation (private preview).

## Review ledger

| Phase | Reviews | Verdict |
|---|---|---|
| spec rev 2 | critic, security, Stripe fact-check | REVISE -> addressed (PR #18) |
| spec rev 3 | adversarial review (`.omc/research/sweep-rev3.md`) | REVISE -> addressed in PR #22; not-adopted list in spec §19 |
| spec rev 4 | independent review (O27-O30) | MERGE AFTER FIXES -> 14 findings addressed in the review-fix commit (own-keys-only account uniqueness, tail rows inherit binding, keys outlive the tail, tail debt as switch cost, own-keys check limits, node account context, contradictions fixed, Q1 as owner question, GC0 moved to 0a, second-binding test, Connect-platform attestation, Phase 9 justified, terminology, 3b partition) |
| spec rev 5 | owner decisions O31-O38 recorded; independent review run (next row) | see Review verdict, rev 5 |
| Review verdict, rev 5 | critic (opus), 2026-11-30 | FIX BEFORE WAVE 2; C1, C2, H1–H4, M1–M4, L1–L2 applied in rev 5.1 |
| GC0 broker-model confirmation | owner, 2026-12-31 | CONFIRMED for broker mode (Escherbridge operates its own Stripe account directly for Aevani, Glitxz, ArdaNova, AZOA); own-keys third-party operation stays gated before Phase 3b live |
| 0a-i to 9 | — | not started |
