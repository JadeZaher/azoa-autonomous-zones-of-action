---
type: implementation-plan
track_id: marketplace-commerce_20261128
revision: 2
---

# Plan: Marketplace commerce

Every phase ships on its own, behind switches that default off (spec I6), in Stripe **test** mode until
Phase 9. Each phase ends with one integrated test sweep, `/security-review` (every phase), the extra review
named, a one-line verdict in the review ledger, then the gate.

Flow tests run against **real SurrealDB** with the **fake Stripe fixture from `feat/commerce-groundwork`**
(spec §3.3; not re-planned here). They assert ledger rows and `ICommerceBalanceReader` output, never mock
call counts. Every concurrency test provokes a real write conflict (spec I11). Partitions:
`metadata.json` -> `partitions` (re-verify against HEAD before any fan-out).

**Prerequisites (other branches, must merge first):** `feat/commerce-groundwork` — fake Stripe fixture,
single tenant-authority resolver, write-conflict retry helper, value-pattern redaction (blocks 0a flow
tests). `feat/oidc-provider` — `IStepUpGuard` in `Services/StepUp`, `tenant_membership` roles, and the
shared C#/TS JCS/SHA3-256 canonical test vectors (blocks 0b and Phase 3 live use; 0a uses the stub).

## Phase table

| Phase | Scope | Days |
|---|---|---|
| 0a | Operator-registered single tenant, single-seller order -> earning -> held -> released -> paid out -> refunded, test mode | 12 |
| 0b | Self-serve onboarding, human roles + real step-up, acting-authority seam, delegation hooks | 8 |
| 1 | Multi-seller, shipping, tax lines, policy versions, rounding | 7 |
| 2 | Disputes, fees, debt reservation protocol, clawback | 10 |
| 3 | Payout batches at scale, parts, send slot, eligibility | 9 |
| 4 | Affiliates | 6 |
| 5 | Storefront API, partner hosts, SDK | 6 |
| 6 | Glitxz single-bidder auctions with holds | 16 |
| 7 | POD + Glitxz resale royalties | 4 |
| 8 | Glitxz migration (no memberships) | 6 |
| 9 | Real-money enablement, GC0 answer, live drill | 6 |
| **Total** | | **90** |

Was ~66. The critic's realistic figure for the old scope was 90-110; this scope is narrower (group bids,
notary, owner share, memberships and delegated administration moved out, ~25-30 days across those follow-on
tracks), but carries the security and concurrency requirements the old estimate lacked.

## Phase 0a — Operator-registered tenant, single-seller slice · ~12 days

**Goal.** One tenant (Aevani, test mode) registered by an operator route; one single-seller order paid,
earning accrued, held, released, paid out, refunded — end to end.

Tasks
- [ ] Move shared Stripe adapters, `StripeCredentials` and the creation fence to `Providers/Stripe/**`
  (spec §3.2); unit-rail tests unchanged as the regression proof. (2 d)
- [ ] Gateway extensions needed by the slice (spec §3.1): transfer with group/metadata, Checkout with
  `transfer_group` + `automatic_tax`, balance with `source_types`/`connect_reserved`, events listing, refund
  status. Commerce scenarios added to the groundwork fake Stripe. (3 d)
- [ ] Models for the full spec §9 schema as used by goods (full party enum incl. `processor_fee` and
  `royalty`; `environment` everywhere; payee-scope ledger uniqueness; payment claim vs payment rows;
  `debt_reservation`, `payout_batch_part`, `tenant_send_slot` declared), field ASSERTs, hash chains.
- [ ] `CommerceSecretProtector` (envelope, versioned sealed-variable KEK, AAD, spec §8.1); two-key
  registration via **operator route**, prefix/environment check, global account uniqueness, account pin.
- [ ] Tenant webhook endpoint + inbox + dispatcher (wrong-mode ignored, endpoint-partitioned rate limit,
  re-fetch, monotone CAS); events reconciler.
- [ ] Order + Checkout via the fence; amount/currency/account assertion at `paid`; allocation with
  largest-remainder rounding; `accrued`.
- [ ] Ship/deliver (buyer-only delivered route); release worker; reader v1 filtered by environment.
- [ ] Batch of one: digest-bound approval through `ICommerceApproval` **stub** (JCS/SHA3-256, passes the
  shared vectors once published; second-human confirmation; live switches refused while stub registered);
  `tenant_send_slot`; float check; find-first + token-bound key.
- [ ] Full refund via AZOA incl. `pending`/`failed`; before release -> `reversed`; after payout -> debt.
- [ ] Circuit breaker states; idle-key health check.
- [ ] Architecture tests: rail separation via `Providers/Stripe/**` only; one reader; no tenant/product
  literals; no Stripe client request logging; no handler reads amounts from `event.data.object`.

Fields `acted_by`, `acting_for_tenant_id`, `via_grant_id`, `policy_version` exist from 0a, so 0b adds no columns.

Flow tests: happy path with balances at each step; crash after transfer create before DB write -> one
transfer; duplicate/out-of-order webhooks; test-mode event on a live-enabled tenant -> zero live rows;
wallet key cannot decrypt a commerce secret, row copy to another tenant fails, KEK rotation keeps paying;
second tenant registering the same account refused; `rk_test_` key on a live credential refused; approve ->
swap payee or destination with same total -> send refused; concurrent send of one batch with a provoked
write conflict -> one transfer; refund before and after payout; switches off / reserve unset -> nothing
sent; leak sentinel across every sink.
Review: `/security-review` + `/code-review high`. Gate: PASS; owner sees the run in Aevani's Stripe test
dashboard. Partition: P0a.

## Phase 0b — Self-serve tenants and the authority seam · ~8 days
Tasks: self-serve onboarding behind KYB approval (spec §7.1); trust tier rows (operator-only) and ceilings;
payee onboarding with controller properties, `transfers` capability in eligibility, cooling-off,
external-account events -> hold, Account Links to payee only; human roles from `tenant_membership`
(`owner`, `finance_approver`; owner does not imply approver) and `IStepUpGuard` replacing the stub (blocked
on `feat/oidc-provider` merge); `ICommerceActingAuthority` seam with own-tenant implementation; never-alone
list with required roles (spec §10.3); delegate hooks (grant re-check, revocation cancels drafts, cumulative
refund cap, AI-agent class, no delegated delivered mark).
Flow tests: two tenants onboarded at runtime complete the slice independently; tenant API key refused on
every never-alone action; owner-only user cannot approve a batch; delegate alone refused on each row;
delegate 10 x (cap−1) refunds -> cumulative cap refuses; grant revoked with draft pending -> approval refused;
new payee batched same day -> skipped and carried; digest conformance against the shared C#/TS vectors.
Review: security + `/code-review high`. Gate: PASS. Partition: P0b.

## Phase 1 — Multi-seller, shipping, tax, policy versions · ~7 days
Tasks: per-seller allocation; shipping to receiving seller; tax line to tenant; policy versioning with hash
chain and tier-ceiling check; partial refunds with line allocation and `needs_allocation` for Dashboard
refunds incl. shipping/tax; `shipping_recovered`; check Stripe Tax on Checkout partial refunds.
Flow tests: two-seller split; policy v2 leaves v1 splits; Dashboard partial refund blocks release; shipping
refund claws from receiving seller; tax refund never touches seller; rounding property test (sum == charge,
residual to tenant, commission floored).
Review: security + `/code-review high`. Gate: PASS. Partition: P1.

## Phase 2 — Disputes, fees, debt reservation · ~10 days
Tasks: dispute ingestion keyed on funds withdrawn (inquiries no reversal); fee timing (tenant at withdrawal;
seller at lost/`product_not_received` for both received and countered fee; countered fee credited on win; seller notified at once and evidence collected through the tenant by the policy deadline); lost -> won; refunds
refused while disputed; debt reservation protocol (spec §9.7); write-off + suspension; integrity reconciler;
dispute evidence (verify file-upload permission name).
Flow tests: lost before/after payout; won after loss; closed-before-created; reversal interleaved with a
batch send under a provoked write conflict nets or reverses once; direct ledger UPDATE flagged by the
reconciler and batch build frozen; seeded property test at 200 seeds against the fake Stripe.
Review: security + `/code-review high` + `oh-my-claudecode:critic` on the debt model. Gate: property test
green. Partition: P2.

## Phase 3 — Payout batches at scale · ~9 days
Tasks: builder per tenant/env/kind with deterministic split into parts (≤ 50 lines, ≤ 64 KiB JCS, lines
sorted by `lineId`); each part held until its own approval; send re-derives the digest; re-price down only
(reduction = new part); partial failure; restricted payee -> failed, amount stays payable, payee held;
operator console routes; AML via `KycAmlStreams.Effective`.
Flow tests: 120-line batch -> 3 parts, part 2 unapproved -> parts 1 and 3 send, 2 held; oversize refusal is
typed, nothing truncated; ineligible payee carried; float shortfall refuses; two batches same tenant ->
serialised by send slot; step-up refused leaves batch untouched.
Review: security + `/code-review high`. Gate: PASS (and `IStepUpGuard` merged for live). Partition: P3.

## Phase 4 — Affiliates · ~6 days
Tasks: HMAC attribution, exclusions, commission frozen and floored, reversal and restore, minimum, KYC at
first payout. Flow tests as before plus delegate-linked refund flagging.
Review: security (attribution privacy) + code review. Gate: PASS. Partition: P4.

## Phase 5 — Storefront API, partner hosts, SDK · ~6 days
Tasks: exact-origin https-only partner-host registry (owner step-up); `request_key` bound to body hash;
catalog rows; route auth inventory; tenant-scoped repositories (I14); SDK `commerce/*` with safe-integer
amounts.
Flow tests: unregistered or `http` return host refused; tenant A token cannot reach any tenant B resource
(orders, refunds, batches); same key different cart refused; SDK tests against MSW.
Review: security (open redirect, IDOR) + `/simplify`. Gate: PASS; Aevani storefront wired in test mode.
Partition: P5.

## Phase 6 — Glitxz single-bidder auctions · ~16 days
Tasks: gateway PI create/confirm/capture/cancel + Tax Calculation hook; `open_lot` claim row; soft close
with `hard_end_at`; holds sized bid + max premium; release at outbid and hammer; per-bidder hold caps;
`charge.expired` handling; re-authorisation state (`reauth_required`) for lots over 96 h; capture;
second-chance fresh authorisation chain; shill refusal and fingerprint flagging; fake-Stripe hold scenarios
(expiry, 3DS, MIT window). (≈2 d of the 16 is fixture work.)
Flow tests: soft-close extension stops at hard end; outbid releases previous hold; concurrent bids with a
provoked lot write conflict -> one leader; crash between capture and DB write adopts; leader hold expiring
-> reauth or void and pass to next; capture failure -> runner-up fresh auth captures; artist's own bid
refused; unsold releases all holds.
Review: security + `/code-review high` + critic on the auction state machine. Gate: PASS. Partition: P6.

## Phase 7 — POD and resale royalties · ~4 days
Tasks: POD on the goods path with artist + platform split (no owner share, O13); Glitxz-only `royalty`
allocation on a later lot of the same work.
Flow tests: POD split; resale credits artist royalty; non-Glitxz tenant gets no royalty.
Review: security + code review. Gate: PASS. Partition: P7.

## Phase 8 — Glitxz migration · ~6 days
Tasks: per-lot cutover; legacy PIs ignored; optional adopt-by-find-first; endpoint count check (≤ 16);
Glitxz app on AZOA routes for new lots. Memberships stay on Glitxz.
Flow tests: legacy PI events are no-ops; adopted lot captures once.
Review: security + migration review with the owner. Gate: a live legacy lot completes untouched during the
cutover window. Partition: P8.

## Phase 9 — Real-money enablement · ~6 days + owner drill
Tasks: **GC0** answer from Stripe support and counsel recorded (or the Stripe App fallback planned as its
own track if "no"); live credential runbook; GC1-GC5 checklist; live drill ($1 order -> refund; $1 payout;
one Glitxz lot with a real hold released); RUNBOOK + `docs/FIAT-RAIL.md`.
Review: security + `/codex:rescue` on the whole money path. Gate: GC0-GC5 recorded; owner flips live
switches personally. Partition: P9.

## Open questions for the owner

Answered 2026-11-28 and recorded as spec §2 O15 (key custody: sealed-variable KEK now, cloud key
vault at the first `established` tenant), O16 (96 h lots, ≤ 6 h extension, longer lots opt-in via
re-authorisation — Phase 6 keeps the re-auth work) and O17 (countered fee follows the received-fee rule; sellers own the dispute).

1. **Fees on other lost reasons** — does "sellers own the dispute" also mean the seller carries both fees
   when a dispute is lost for reasons other than non-delivery (e.g. `product_unacceptable`, not as
   described)? Options: (a) yes, seller carries both fees for any lost reason tied to their goods
   (recommended; matches seller ownership); (b) no, non-delivery only, tenant carries the rest (current spec
   text). Note: this would amend O10.

Stated default: every tenant starts with every batch manual with step-up (threshold 0).

## What is deliberately not in this track

- Follow-on tracks (spec §18) with triggers: `commerce-group-bids`, `commerce-notary-record`,
  `commerce-pod-owner-share`, `commerce-memberships`, `commerce-delegated-admin`.
- Managed fractional custody; non-USD; tax computation/filing; invoicing for clawback; embedded Checkout;
  buyer KYC; extended/incremental authorisation and overcapture; any coupling to the unit rail.
- The fake Stripe fixture, tenant-authority resolver, write-conflict helper and value-pattern redaction
  (`feat/commerce-groundwork`); OIDC, `IStepUpGuard`, `tenant_membership`, canonical test vectors
  (`feat/oidc-provider`).

## Review ledger

| Phase | Reviews | Verdict |
|---|---|---|
| spec rev 2 | critic, security, Stripe fact-check (2026-11-28) | REVISE -> addressed in rev 2; not-adopted list in spec §19 |
| 0a-9 | — | not started |
