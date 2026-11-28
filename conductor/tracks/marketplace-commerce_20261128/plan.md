---
type: implementation-plan
track_id: marketplace-commerce_20261128
---

# Plan: Marketplace commerce

Every phase ships on its own, behind switches that default off (spec I6), in Stripe **test** mode until
Phase 9. Each phase ends with: one integrated test sweep, `/security-review` (mandatory on every phase),
plus the extra review named, a one-line verdict recorded here, then the gate.

Flow tests run against **real SurrealDB** (the existing integration fixture) with a **fake Stripe at the
process edge** (an HTTP fake behind `StripeCredentials.ApiBaseUrl`, honouring idempotency keys, list
filters and crash injection). They assert ledger rows and `ICommerceBalanceReader` output, never mock call
counts. File partitions are in `metadata.json` -> `partitions` (re-verify against HEAD before any fan-out).

## Phase 0 — Thin vertical slice (Aevani, test mode, single seller) · ~10 days

**Goal.** One single-seller order paid, earning recorded, held, released, paid out, refunded, end to end.

Tasks
- [ ] `commerce_tenant`, `commerce_policy` (immutable, versioned; only the fields Phase 0 uses), `commerce_payee`, `commerce_order`, `commerce_order_line`, `commerce_payment`, `commerce_allocation`, `commerce_earning`, `commerce_ledger_event`, `commerce_refund`, `payout_batch`, `payout_instruction`, `payee_account_lock`, `commerce_stripe_credential`, `commerce_webhook_endpoint`, `commerce_webhook_event` as SurrealForge C# models with the spec §8 unique indexes.
- [ ] `StripeCredentialProtector` + resolver (per tenant, redacted); registration route validates a restricted key and pins the account id.
- [ ] Tenant webhook endpoint `/api/commerce/webhooks/stripe/{endpointId}` + inbox + dispatcher (re-fetch, monotone CAS).
- [ ] Order + hosted Checkout Session via the creation fence; `checkout.session.completed` -> `paid` -> allocation + `accrued`.
- [ ] Ship/deliver routes; release worker (`release_at`); `ICommerceBalanceReader` v1.
- [ ] Single-payee payout instruction (batch of one, approval via `IStepUpGuard`, float check) with find-first + `azoa-cx-po-<id>`.
- [ ] Full refund via AZOA: before release -> `reversed`; after payout -> nettable `debt`.
- [ ] Architecture tests: rail separation (spec §13), one-reader, and no tenant ids/product names as literals.
- [ ] Self-serve tenant onboarding (KYB-approved precondition), all tenant state as rows (spec §6a); `acted_by` / `acting_for_tenant_id` / `via_grant_id` on every command and ledger event; `ICommerceActingAuthority` seam with own-tenant-only implementation (delegation plugs in later) and the spec §17 never-alone list enforced.

Flow tests (added): two tenants onboarded at runtime with no config change each complete the slice independently; a delegate alone is refused on every §17 action.

Flow tests: happy path paid->accrued->released->transferred (balances at each step); crash after Stripe transfer create before DB write -> resume adopts, one transfer; duplicate and out-of-order webhooks; cross-tenant event rejected; refund before and after payout; switch off / reserve unset -> nothing sent; sentinel key never logged.
Review: `/security-review` + `/code-review high` (money correctness).
Gate: verdicts PASS; owner sees a test-mode run in the Aevani Stripe test dashboard.
Partition: P0 (see metadata).

## Phase 1 — Multi-seller orders, shipping, tax lines, policy versions · ~6 days
Tasks: per-seller allocation with platform fee on item price only, shipping to receiving seller, tax line to tenant; policy versioning API (new version, never rewrite); partial refunds with line allocation (AZOA-created) and `needs_allocation` hold for Dashboard refunds incl. shipping/tax; `shipping_recovered`.
Flow tests: two-seller order split matches policy; policy v2 after paid order leaves v1 splits; multi-seller Dashboard partial refund blocks release until allocated; shipping refund claws from receiving seller; tax refund never touches seller.
Review: security + `/code-review high`. Gate: verdicts PASS. Partition: P1.

## Phase 2 — Disputes and clawback · ~5 days
Tasks: dispute ingestion, reserved vs nettable debt, transfer reversal attempt for unpaid-out connected balances, dispute fee bearer, won -> named credits; batch netting of `nettableDebt`.
Flow tests: dispute lost before/after payout; won after loss restores via credits; closed-before-created; seeded property test (charge, transfers with crash, refunds, disputes, allocations, batches over one/two sellers) checking the reader against fake Stripe after each step.
Review: security + `/code-review high` + `oh-my-claudecode:critic` on the debt model. Gate: property test green at 200 seeds. Partition: P2.

## Phase 3 — Payout batches at scale, KYB/KYC/AML eligibility · ~5 days
Tasks: batch builder per tenant/kind, approval with step-up, re-price-down-only at send, per-instruction claims, partial failure, operator console routes; KYB at seller approval and AML via `KycAmlStreams.Effective`.
Flow tests: batch with an ineligible payee skips and carries; float shortfall refuses whole batch; step-up refused leaves batch untouched; concurrent send of one batch sends once.
Review: security + `/code-review high`. Gate: verdicts PASS. Partition: P3.

## Phase 4 — Affiliates · ~5 days
Tasks: HMAC attribution (60 days, no raw IP/UA), self-purchase/own-product exclusion, commission accrual frozen at order, reversal and `commission_restored`, $50 minimum, KYC at first payout.
Flow tests: attributed order accrues 2.5% of items; self purchase none; refund reverses proportionally; dispute won restores; under-minimum carries; clawback after payout nets later batch.
Review: security (privacy of attribution) + code review. Gate: PASS. Partition: P4.

## Phase 5 — Storefront API, partner hosts, SDK · ~4 days
Tasks: partner-host registry and return-URL enforcement; OIDC tenant resolution; `sdk/azoa-wallet/src/commerce/*`; route auth inventory; optional embedded Checkout design note.
Flow tests: unregistered return host refused; token for tenant A cannot touch tenant B order; SDK slice tests against MSW.
Review: security (open redirect, IDOR) + `/simplify`. Gate: PASS; Aevani storefront wired in test mode. Partition: P5.

## Phase 6 — Glitxz auctions with holds, soft close, group bids · ~10 days
Tasks: lots, bids, holds (manual capture), leader-only hold, re-auth before `capture_before`, soft close, unsold, capture, group bids with step-up per share, single shipping address, capture-failure policy (Q2).
Flow tests: soft-close extension; outbid releases previous hold; crash between capture and DB write adopts; hold expiring before end forces re-auth or voids bid; group with one unauthorised member cannot bid; unsold releases all holds.
Review: security + `/code-review high` + critic on the auction state machine. Gate: PASS. Partition: P6.

## Phase 7 — Notary ownership record, POD, royalties · ~5 days
Tasks: append-only signed hash-chained record; POD orders on the Phase 1 path with artist/platform split; owner share computed only when `owner_share.enabled` (off; counsel); Glitxz-only resale royalty allocation.
Flow tests: chain verification detects tamper; group win writes owners; POD split; owner-share switch off -> no owner allocation.
Review: security (signing key use) + critic. Gate: PASS; owner-share stays off. Partition: P7.

## Phase 8 — Glitxz migration and memberships · ~4 days
Tasks: per-lot cutover; legacy PIs ignored; optional adopt-by-find-first; Billing subscription event ingestion for entitlement; Glitxz app switched to AZOA routes for new lots.
Flow tests: legacy PI events are no-ops; adopted lot captures once; subscription renew/cancel updates entitlement.
Review: security + migration review with the owner. Gate: a live-bidding Glitxz lot on the legacy path completes during the cutover window untouched. Partition: P8.

## Phase 9 — Real-money enablement (last, gated) · ~3 days + owner drill
Tasks: live credential registration runbook per tenant; GC1-GC5 checklist; live drill: one $1 Aevani order -> refund, one $1 payout to an owner-controlled connected account, one Glitxz test lot with a real hold released; RUNBOOK + `docs/FIAT-RAIL.md` updates.
Review: security + `/codex:rescue` independent pass on the whole money path. Gate: owner records GC5 regulatory sign-offs and flips live switches personally. Partition: P9.

Total rough size: ~57 engineering days.

## Open questions for the owner

1. **Unrecoverable seller debt** (seller leaves with nettable debt and no future earnings). Options: (a) tenant absorbs after N days and suspends the seller; (b) keep debt open indefinitely; (c) recover via Stripe transfer reversal even after the connected account has paid out. **Recommend (a), N = 180.**
2. **Auction capture failure** (winner's or one group member's capture fails). Options: (a) win fails, second-chance offer to the next bidder with a live hold; (b) other group members may cover the shortfall within 24 h, else (a); (c) lot ends unsold. **Recommend (b) for groups, (a) otherwise.**
3. **Dispute fee bearer** (Aevani policy is silent). Options: (a) tenant; (b) seller(s) by allocation share; (c) seller only when the dispute is lost for non-delivery. **Recommend (c).**
4. **POD owner share before securities counsel.** Options: (a) not computed at all, artist + platform only; (b) computed and escrowed as a ledger liability, not paid; (c) paid to the artist. **Recommend (a)** — no liability accrues before counsel.
5. **Tax source.** Options: (a) Stripe Tax `automatic_tax` on the tenant's Checkout Session; (b) tenant supplies tax amounts per order; (c) both, per tenant. **Recommend (a)** for both tenants.
6. **Delegate refunds** (a delegate tenant such as OverseasGenAI issuing refunds for a client tenant). Options: (a) delegates may refund within policy alone; (b) alone up to a per-grant amount cap, above it tenant step-up; (c) never alone. **Recommend (b)** with the cap unset = (c).

Stated default (formerly an open question): every tenant, Glitxz and new tenants included, starts with
Aevani's payout approval rule (every batch manual with step-up, threshold 0); a tenant may relax it only
through a policy version activated by the tenant itself.

## What is deliberately not in this track

- Managed fractional custody or any on-chain representation of ownership (deferred; notary record only).
- Paying recorded owners any POD share before securities counsel signs off.
- Tax computation, filing or remittance; marketplace-facilitator registration.
- Non-USD currencies; cross-border connected accounts beyond Stripe's supported set.
- Invoicing payees for clawback (owner rule: net against later batches only).
- Embedded Checkout before Phase 5; native card fields in storefronts.
- Any coupling to the unit rail: goods payments never mint, redeem or move platform units.
- Buyer KYC; resale royalties for resales outside Glitxz.
- The OIDC provider and `IStepUpGuard` (other session; consumed here).

## Review ledger

| Phase | Reviews | Verdict |
|---|---|---|
| 0-9 | — | not started |
