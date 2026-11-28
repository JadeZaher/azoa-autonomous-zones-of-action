---
type: implementation-plan
track_id: marketplace-commerce_20261128
revision: 3
---

# Plan: Marketplace commerce (Escherbridge broker account)

Every phase ships behind switches that default off, in Stripe **test** mode on the Escherbridge account until
Phase 9. Each phase ends with one integrated sweep, `/security-review`, the named extra review, a one-line
verdict in the ledger, then the gate. Flow tests use real SurrealDB and the fake Stripe fixture on main
(`tests/AZOA.WebAPI.Tests/Fiat/FakeStripe/**`, #20), extended with a **shared-account** mode: one balance,
both rails' objects, foreign objects. Concurrency tests provoke real write conflicts.

**Dependencies.** On main: fake Stripe, tenant-authority resolver, write-conflict retry, value-pattern
redaction (#20). Pending: `feat/oidc-provider` (`IStepUpGuard`, `tenant_membership`, JCS/SHA3-256 vectors) —
blocks 0b and live Phase 3. Removed: any dependency on tenants creating Stripe keys or endpoints; the GC0
Stripe/counsel answer (moved to the BYO track). New: the owner's Escherbridge payout-setting decision (GC2)
and counsel's broker review (GC5).

## Phase table

| Phase | Scope | Days (rev 2 -> rev 3) |
|---|---|---|
| 0a | Single tenant on the broker; order -> earning -> held -> released -> paid out -> refunded; tenant sub-balance; commerce endpoint + foreign quarantine; unit-rail coexistence proof | 12 -> **10** |
| 0b | Human roles + real step-up, operator actions, acting-authority seam, delegation hooks, second tenant | 8 -> **6** |
| 1 | Multi-seller, shipping, tax, policy versions, rounding, descriptor/receipt per product | 7 -> **7** |
| 2 | Disputes, fees, debt reservation; sub-balance effects; negative sub-balance + freeze | 10 -> **11** |
| 3 | Batches at scale; node send slot; tenant + node float checks; node treasury reconciliation | 9 -> **11** |
| 4 | Affiliates | 6 -> **6** |
| 5 | Storefront API, partner hosts, SDK | 6 -> **6** |
| 6 | Glitxz single-bidder auctions | 16 -> **16** |
| 7 | POD + royalties | 4 -> **4** |
| 8 | Glitxz migration to Escherbridge (re-onboard artists; no cross-account adopt) | 6 -> **5** |
| 9 | Live enablement, broker review, drill | 6 -> **5** |
| **Total** | | 90 -> **87** |

Phase 0a shrinks by **2 days net**: about 4.5 days removed (per-tenant envelope/KEK protector ~2, two-key
registration with prefix and global-uniqueness checks ~1, per-tenant endpoints ~1, tenant revoked-key
circuit ~0.5) and about 2.5 added (tenant sub-balance ledger and balance-transaction worker ~1.5, foreign
quarantine and unit-rail coexistence proof ~1). The commingled balance costs more than it saves overall:
Phases 2 and 3 grow by 3 days for isolation and node reconciliation.

## Phase 0a — Single tenant on the broker · ~10 days
Tasks
- [ ] Move shared adapters + creation fence to `Providers/Stripe/**` (pure rename for unit rail).
- [ ] Gateway extensions for the slice (Checkout with metadata, transfer_group, descriptor suffix,
  automatic tax; transfer with group/metadata; balance and balance transactions; events; refund status).
- [ ] Commerce restricted key + endpoint secret in node config (`Commerce:Stripe:{env}:*`); idle-key probe.
- [ ] Models (spec §9): tenant, trust, policy, catalog, connected account, payee, order/lines, payment
  claim/payment, allocation, earning, ledger events, refund, batch/part/instruction, `tenant_funds(_event)`,
  `node_send_slot`, `stripe_foreign_object`, webhook event; ASSERTs; hash chains.
- [ ] Operator route registers Aevani (descriptor suffix, capabilities).
- [ ] Commerce endpoint: verify, wrong-mode ignore, re-fetch, ownership by own row (I16), foreign quarantine.
- [ ] Order + Checkout; `paid` assertions; allocation; `accrued`; `charge_pending` -> `charge_available`.
- [ ] Ship/deliver; release worker; reader incl. sub-balance.
- [ ] Batch of one via `ICommerceApproval` stub (JCS/SHA3-256), tenant + node float checks, find-first.
- [ ] Full refund (debits sub-balance; refuses below zero without operator approval).
- [ ] Architecture tests: rails via `Providers/Stripe/**` only; one reader; no literals; no client logging;
  no reads from `event.data.object`; goods objects never carry `azoa_intent_id`.
Flow tests: happy path with payee balances **and** sub-balance at each step; crash after transfer create ->
one transfer; duplicate/out-of-order webhooks; test event on live endpoint ignored; **every goods event type
delivered to the unit endpoint changes no unit-rail row**; a Dashboard charge arrives -> quarantined, no
ledger rows; Dashboard refund on an AZOA charge -> resolved to its order; approve -> swap payee -> send
refused; concurrent send with a provoked write conflict -> one transfer; switches off -> nothing sent; leak
sentinel across sinks.
Review: security + `/code-review high`. Gate: PASS; owner sees the run in the Escherbridge test dashboard
with the Aevani descriptor suffix. Partition: P0a.

## Phase 0b — Roles, operator actions, second tenant · ~6 days
Tasks: `tenant_membership` roles and `IStepUpGuard` replacing the stub; node-operator actions with
Escherbridge operator step-up and audit chain; `ICommerceActingAuthority` seam; never-alone table (money ->
`finance_approver`, configuration -> `owner`); delegation hooks; register Glitxz as a second tenant; shared
connected account for a seller on both.
Flow tests: tenant API key refused on every never-alone action; owner-only user cannot approve; delegate
cumulative cap; grant revoked -> draft refused; one seller on two tenants: debt at A never nets from B;
digest conformance against the shared vectors.
Review: security + `/code-review high`. Gate: PASS. Partition: P0b.

## Phase 1 — Multi-seller, tax, policy, presentation · ~7 days
Tasks: as revision 2, plus per-product receipts naming Escherbridge as seller of record; descriptor
composition checked in test mode; Escherbridge tax liability posting.
Flow tests: as revision 2 plus a receipt per product; tax never in a sub-balance.
Review: security + `/code-review high`. Gate: PASS. Partition: P1.

## Phase 2 — Disputes and isolation under stress · ~11 days
Tasks: as revision 2 (sellers own the dispute, fees per O18, reservation protocol, write-off, integrity
reconciler), plus sub-balance postings for withdrawals/reinstatements/fees, negative sub-balance -> freeze ->
tenant debt to Escherbridge recovered from next pay-ins.
Flow tests: as revision 2 plus: tenant A dispute spike drives A negative -> A frozen, **B's batch still sends
and B's sub-balance is unchanged**; A recovers from next pay-ins.
Review: security + `/code-review high` + critic on debt and isolation. Gate: property test (200 seeds, two
tenants on one balance) green. Partition: P2.

## Phase 3 — Batches at scale and node reconciliation · ~11 days
Tasks: as revision 2 (deterministic parts, part held until approved, re-derived digest), plus
`node_send_slot`; node check (Stripe card available − connect_reserved − part ≥ node reserve + Σ other
tenants' cleared); `Services/Treasury/StripeBalanceCheck` with published-total interfaces from both rails;
node circuit; behaviour under Escherbridge automatic payouts.
Flow tests: two tenants' batches serialised; A's batch exceeding A's cleared funds refused while Stripe
balance would allow it; fake automatic payout sweeps the balance -> sends refuse, circuit opens; reconciler
mismatch per source type opens the circuit.
Review: security + `/code-review high`. Gate: PASS (and `IStepUpGuard` merged for live). Partition: P3.

## Phases 4-7 — as revision 2
Affiliates (6), storefront/SDK (6), single-bidder auctions (16, holds carry the Glitxz suffix and post to
Glitxz's sub-balance at capture), POD + royalties (4).

## Phase 8 — Glitxz migration to Escherbridge · ~5 days
Tasks: new lots on Escherbridge; legacy lots finish on the legacy path; artists re-onboard as Escherbridge
connected accounts; if the legacy flow is on Escherbridge, its objects stay quarantined unless the owner
adopts a lot.
Gate: a legacy lot completes untouched during cutover. Partition: P8.

## Phase 9 — Real money · ~5 days + drill
Tasks: GC1-GC5 (node key and endpoint; payout setting and reserves; broker review by counsel; regulatory
sign-offs); live drill ($1 order per product with its descriptor -> refund; $1 payout; one Glitxz lot hold
released); RUNBOOK + `docs/FIAT-RAIL.md` (shared account, two endpoints).
Review: security + `/codex:rescue`. Gate: owner flips live switches personally. Partition: P9.

## Open questions for the owner

1. **Escherbridge automatic payouts** — the account pays out daily (2-day delay), which sweeps the balance
   that tenants' transfers and refunds draw on. Options: (a) switch Escherbridge to **manual payouts**;
   Escherbridge withdraws only its own share through an operator action that the treasury check bounds
   (recommended); (b) keep automatic payouts and rely on a Stripe minimum-balance setting (unverified for a
   platform's own account); (c) keep automatic payouts and accept that goods sends refuse whenever the sweep
   leaves too little.
2. **Shared sellers' debt across products** — one seller with one connected account sells on Aevani and
   Glitxz. Options: (a) **no cross-tenant netting**: each product recovers its own seller debt (recommended;
   keeps products' books separate); (b) net a seller's debt at one product from earnings at another.

Decided (O20): outside ventures bring their own Stripe account — follow-on `commerce-byo-stripe-account`.

## What is deliberately not in this track

- **Bring your own Stripe account** (`commerce-byo-stripe-account`): outside OverseasGenAI ventures as their
  own MoR, with tenant-scoped keys, per-tenant endpoints and the third-party-operation legal gate. Design
  starting point: `byo-stripe-account.md`. Trigger: the first outside venture is ready to take payments.
- Group bids, notary record, POD owner share, memberships, delegated admin beyond the seam (spec §18).
- Custody, non-USD, tax computation, clawback invoices, embedded Checkout, buyer KYC, extended/incremental
  authorisation, cross-tenant netting.

## Review ledger

| Phase | Reviews | Verdict |
|---|---|---|
| spec rev 2 | critic, security, Stripe fact-check | REVISE -> addressed (PR #18) |
| spec rev 3 | — (broker model; needs a fresh adversarial pass on §8.3-8.4 and §9.11 before 0a) | not reviewed |
| 0a-9 | — | not started |
