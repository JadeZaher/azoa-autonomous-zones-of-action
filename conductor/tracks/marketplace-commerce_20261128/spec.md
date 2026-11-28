---
type: spec
track_id: marketplace-commerce_20261128
title: "Marketplace commerce: card checkout, order splits, refunds, disputes and payouts for first-party products"
status: pending
supersedes_decision: D45
decision: D56, D57
revision: 3 (2026-11-28, Escherbridge broker account replaces tenant-owned accounts)
---

# Track Specification: Marketplace commerce

## 1. Goal

AZOA takes card payments for goods for the node operator's first-party products, splits each order between
sellers/artists, the product (the tenant) and affiliates, handles refunds and disputes, and pays out. First
two tenants: **Aevani** (multi-seller goods store) and **Glitxz** (timed art auctions; print-on-demand).

**Revision 3 (D57):** there is **one Stripe platform account, Escherbridge, LLC's**, owned by the node
operator. It takes every card payment for Aevani and Glitxz and pays their sellers, artists and affiliates as
connected accounts under it. Each product is a **tenant of the ledger**, not a Stripe account. This reverses
O2 (tenant keeps its own Stripe account). Outside ventures deployed by OverseasGenAI bring their own Stripe
account later; that mode is the follow-on track `commerce-byo-stripe-account` (§18), starting from
[`byo-stripe-account.md`](byo-stripe-account.md).

Where a section says "unchanged from revision 2", the full text is `git show 7d9d4e35:conductor/tracks/marketplace-commerce_20261128/spec.md` (PR #18) and still binds.

D45 reversal (D56), D43 and D44 still bind: this is a second, separate **goods rail**; it never makes fiat a
unit rail, even though both rails now share one Stripe account (§8.4, §15).

## 2. Owner decisions encoded (2026-11-28)

| # | Decision | Where it lands |
|---|---|---|
| O1 | AZOA runs commerce for both products, checkout included; supersedes D45 | §1, D56 |
| ~~O2~~ | ~~Each tenant keeps its own Stripe account as MoR~~ — **superseded by O19** for first-party products; kept for outside ventures (O20) | — |
| O3 | Aevani money policy, all as tenant configuration | §6 |
| O4 | Glitxz: soft-close auctions, holds, group bids, notary record, POD owner share (counsel first), Glitxz-only royalties, memberships | §12; group bids, notary, owner share, memberships -> follow-on tracks (§18) |
| O5 | Sign-in via AZOA OIDC; one KYC/KYB/AML provider per node (Identomat) | §14 |
| O6 | Return URLs only for registered partner hosts | §11 |
| O7 | Tenants are provisioned dynamically; a tenant may be administered by another under a delegation grant | §7, §10. Under O20 self-serve tenants on the broker are first-party only |
| O8 | Unrecoverable seller debt: tenant absorbs after N days (default 180) and the seller is suspended | §9.5 |
| O9 | Capture failure: group cover window (follow-on); single winners get a second-chance offer | §12.3 |
| O10, O17, O18 | **Sellers own the dispute.** Lost for any reason: both Stripe fees (received, countered) become the seller(s)' debt by allocation share; won: tenant keeps the non-returnable received fee, Stripe returns the countered fee; fees sit on the tenant's loss account while open | §9.4 |
| O11 | Tax v1: Stripe Tax on the Stripe account — now **Escherbridge's** registrations (O19) | §16 |
| O12 | Affiliates KYC at first payout | §6, §14 |
| O13 | POD owner share not computed before counsel | §12.5 |
| O14 | Delegate refunds alone only up to a per-grant cap, cumulative | §10.4 |
| ~~O15~~ | ~~Commerce KEK in a sealed Railway variable~~ — moot for v1: no per-tenant secrets exist. Carried to the BYO track | — |
| O16 | 96 h continuous-hold lots, ≤ 6 h total soft-close extension; longer lots opt-in via re-authorisation | §12.1, §12.4 |
| **O19** | "i would like to use my escherbidge account as the main broker": **Escherbridge, LLC's Stripe account is the one platform account** for first-party products; Escherbridge is merchant of record for each | §1, §5, §8, D57 |
| **O20** | First-party products (Aevani, Glitxz) run on the broker; **outside ventures bring their own Stripe account** and stay their own MoR — a later follow-on track, trigger: first outside venture ready to take payments | §18 |

| **O21** | Escherbridge switches to **manual payouts**: nothing leaves the Stripe balance automatically; Escherbridge withdraws only its own share through an operator action bounded by the treasury check. Switching the live account's schedule is an owner action in the Stripe Dashboard and a launch gate (GC2); the test account is switched too so tests match | §9.11, §15 |
| **O22** | **Net seller debt across products**: a seller's debt on one sub-product may be recovered from their earnings on another under the same broker, as a broker-level operation; off until every sub-product's seller agreement carries a set-off clause | §7.3, §9.12 |

| **O23** | Aevani and Glitxz are **divisions/brands of Escherbridge, LLC**, not separate legal entities; the broker model stands. Written confirmation by the owner / counsel is a launch-gate line (GC5), not a blocker for test-mode work | §15 |
| **O24** | **Set-off undo:** when the earning that funded a set-off is later refunded or disputed, the set-off is **reversed** — the creditor product reimburses the funding product and the seller's original debt reopens; no product ever pays another's loss | §9.12 |
| **O25** | **Escherbridge Dashboard:** only the owner, with two-factor, may create charges or refunds there; everything else goes through AZOA; Dashboard-created objects are quarantined and reconciled; restricting team access is an owner action and a launch gate | §8.4, §15 |
| **O26** | **Refund while the product's own money is pending:** the refund goes out at once, advanced from Escherbridge's earmarked share, booked as that sub-product's debt until its funds clear, capped per sub-product (`funds.refund_advance_cap_minor`); above the cap the refund waits | §9.3, §9.11 |

Node operator: **Escherbridge** (delegation-track decision).

## 3. Grounding: what exists today

Verified against `origin/main` at `fcfce4ec`.

**The Escherbridge Stripe account (test mode, owner-verified 2026-11-28):** type `standard`, US;
`card_payments` and `transfers` active; no connected accounts; **one webhook endpoint already pointing at
AZOA's unit-rail route `/api/fiat/webhook/stripe`, subscribed to all events**; payouts **daily with a 2-day
delay** (automatic); `debit_negative_balances = true`.

| Exists | Path | Reused how |
|---|---|---|
| Node Stripe credentials per environment from `FiatOptions.ForEnvironment`; `StripeCredentials` record and Bearer adapter | `Providers/Fiat/StripeGateway.cs:11`, `:250-255`; `Controllers/StripeWebhookController.cs:65-66` | Adapter moves to `Providers/Stripe/**` (§3.2). Commerce gets **its own restricted key on the same account** in node config (§8.1), not the unit rail's key. |
| Creation fence (`<prefix><rowId>-<creationToken>`) | `Providers/Fiat/AGENTS.md` §creation-fence, `FiatHostedCreation.cs` | Moved to `Providers/Stripe/**`; I1 uses the token form. |
| Connect transfer create | `Providers/Fiat/StripeConnectGateway.cs:305-378` (hardcodes `transfer_group` `:329`, only `metadata[azoa_intent_id]` `:324-327`) | Shape only; commerce needs new parameters (§3.1). |
| Transfer reversal, refund list-by-PI | `Providers/Fiat/StripeTransferReversal.cs`, `IStripeRefundGateway.cs` | Moved to neutral namespace. |
| Unit-rail webhook inbox with an `Ignored` outcome | `Controllers/StripeWebhookController.cs`, `Services/Fiat/StripeWebhookInbox.cs:28,140-175`; correlation reads `client_reference_id` then `metadata[azoa_intent_id]` (`:378-383`) | **The unit rail does not ignore goods refunds and disputes today**: `FiatReversalEventHandler.ApplyRefundAsync` (`Services/Fiat/Reversal/FiatReversalEventHandler.cs:123-141`) and `ApplyDisputeAsync` (`:146-203`) upsert a `fiat_reversal` row even with no lot, as `Unmatched` "recorded for the operator's books" (`:448-462`). Commerce therefore changes this handler (§8.4 coexistence rule, slice P0a-i-s5). |
| Unit-rail connected-account payout events | `Services/Fiat/OffRamp/BankPayoutEventHandler.cs:3` ("connected-account payout events") | Implies Connect events already reach the unit endpoint; topology re-checked in Phase 0a-i (§8.3). |
| Unit-rail payout float | `Services/Fiat/OffRamp/TenantPayoutFunding.cs`, `TenantPayoutFloat.cs` | Not reused; but unit-rail payouts now draw on the **same Stripe balance** (§9.11).

Rev 3 review (`.omc/research/sweep-rev3.md`, untracked) — every finding fixed in the text except:

| Finding | Not adopted because |
|---|---|
| B1 option (a): keep `Unmatched` rows and hide them from unit queues | Two books would describe one refund; option (b) ignores goods-owned objects through `IStripeObjectOwnership` and keeps the operator-books record for unit charges. |
| B2 option: move the unit-liability interface into Phase 0a | Implementing a correct unit-rail liability total is unit-rail work with its own review; 0a-2 use a refusing ceiling (`Commerce:UnitLiabilityCeilingMinor`), the interface lands in Phase 3. |
| H3 option (c): set off only from earnings past the dispute window | Owner chose reversal (O24). |
| H1 "book an explicit intra-day `operator_adjust` advance" | Superseded by O26's named `refund_advance` kind with a cap. |
| B4 list: `DeploymentService`, `ActionGraphBundleManager` as direct `IHolonStore` callers | Checked: `DeploymentService` and `Mcp/Tools/ActionAuthorTool.cs` write through `IHolonManager`, and `ActionGraphBundleManager` has no holon-store reference; the store-layer guard covers them either way, and each keeps a flow test. |
 |
| Tenant authority resolver, write-conflict retry, value-pattern redaction, fake Stripe fixture | merged in #20 (`2a11a787`): `Helpers/TenantAuthority*`, `SurrealNativePreparationStore.cs`, `tests/.../Core/SecretRedactionFlowTests.cs`, `tests/AZOA.WebAPI.Tests/Fiat/FakeStripe/**` | Prerequisites now on main (§3.3). |
| `IStepUpGuard`, `tenant_membership` roles | `Services/StepUp` on `feat/oidc-provider` (unmerged); identity-tenancy.md §13/§13.1 | §10. Blocks 0b and live Phase 3. |
| AML read | `KycAmlStreams.Effective(lineage)` (`Services/Kyc/KycScreeningSources.cs:162`) | Payee eligibility. |
| Runtime DB role `EDITOR` | `docs/NODE-HOST.md:130` | Append-only is convention + hash chain (I13). |

### 3.1 Gateway extensions (new adapter work)

| Endpoint / parameter | Used by |
|---|---|
| Transfer create with `transfer_group`, free metadata, optional `source_transaction`; list by group | payouts (§9.8), find-first |
| Checkout Session with `payment_intent_data[transfer_group]`, `[metadata]`, `[statement_descriptor_suffix]`, `automatic_tax`, `expires_at` | orders (§5) |
| PaymentIntent create (manual capture, descriptor suffix, metadata), capture, cancel; Tax Calculation hook | auctions (§12) |
| Balance transaction retrieve (`available_on`, `fee`, `source_type`) | tenant sub-balance (§9.11) |
| `GET /v1/balance` (`available[].source_types`, `pending`, `connect_reserved`) | node reconciliation (§9.11) |
| `GET /v1/events` platform + per connected account | reconciler (§8.4) |
| Refund create/retrieve (`pending`/`failed`) | §9.3 |
| Account create (controller properties), Account Link, account retrieve | payees (§7.3) |

### 3.2 Neutral Stripe namespace

The shared HTTP adapter, `StripeCredentials`, refund/transfer/reversal adapters and the creation fence move
to `Providers/Stripe/**`, a pure rename for the unit rail. Both rails depend on it; neither depends on the
other (§15).

### 3.3 Prerequisites

On main (#20): fake Stripe fixture, tenant-authority resolver, write-conflict retry helper, value-pattern
redaction. Pending: `feat/oidc-provider` (`IStepUpGuard`, `tenant_membership`, shared JCS/SHA3-256 test
vectors). This track adds commerce scenarios to the fixture (holds, balance transactions, source types,
foreign objects on a shared account), not the fixture.

## 4. Invariants

- **I1 Claim before send, token-bound key** `azoa-cx-<kind>-<rowId>-<creationToken>`; a refused claim is
  re-opened as a new incarnation with a new token.
- **I2 Find-first reconciliation** before any create on a stale claim; found objects are adopted.
- **I3 One reader.** Every payee balance and every **tenant sub-balance** comes from
  `ICommerceBalanceReader`, filtered by `(tenant_id, environment)`.
- **I4 Explicit event types**; credits name the row they undo.
- **I5 Reserved vs nettable debt** (§9.7).
- **I6 Money switches off by default**; unset number = refuse.
- **I7 Keys derive from row ids + creation token.**
- **I8 No DB transaction spans a Stripe call**; exclusion across calls is by claim rows.
- **I9 Body is never an authority**; re-fetch; no handler reads amount, status or account from
  `event.data.object`.
- **I10 Lock order** `commerce_order` -> `commerce_earning` -> `affiliate_commission` -> `payee_account` ->
  `tenant_funds`, as version CAS.
- **I11 Write conflict = re-read and bounded retry** via the shared helper; concurrency tests provoke real
  write conflicts.
- **I12 Environment partition** on every money row and query.
- **I13 Tamper evidence**: hash chains on ledger, policy and tenant-funds rows; reconciler.
- **I14 Tenant scope on every read**; random ids; unknown and disabled ids both 404.
- **I15 Tenant money isolation (new).** A transfer, refund or fee for tenant A is debited from A's
  sub-balance and **never** from another tenant's, even though Stripe holds one commingled balance. A send
  that would take A's cleared sub-balance below A's reserve refuses.
- **I16 Ownership from AZOA's own row (new).** The tenant (and the rail) of a Stripe object is the one on
  the AZOA row that created it, found by Stripe id. Metadata (`azoa_rail`, `azoa_tenant`) and
  `transfer_group` are routing hints only. An object with no AZOA row is **foreign** and quarantined.

## 5. Payment model

**SC&T on the Escherbridge platform account.** Escherbridge is merchant of record for every first-party
charge. Payees are connected accounts of Escherbridge created with **controller properties**
(`controller.losses.payments = application` — Escherbridge bears negative connected balances, as SC&T
requires; Stripe-hosted onboarding; `requirement_collection = stripe`). Connected-account dashboard: the
**Express** dashboard (or none), not `full`. Checked 2026-11-28 ([risk management](https://docs.stripe.com/connect/risk-management), [integration recommendations](https://docs.stripe.com/connect/integration-recommendations)): platform-borne losses are **not** compatible with the full Dashboard; connected accounts get Express or embedded/none. Shared sellers therefore see only the Express or embedded dashboard. Connect platform onboarding of the Escherbridge account (platform profile, marketplace business model) is a GC1 item.

Other Stripe constraints (checked 2026-11-28): funds segregation on a platform balance is private preview only and is
**not** relied on — the ledger sub-balances are the mechanism; transfers without `source_transaction` fail when available is
short and are not retried; SC&T needs platform and connected accounts in the same region (US corridor exceptions); "The
platform is always responsible for its own negative balances." **Unverified, confirm with Stripe support before live:** that
this account can be enabled as a Connect platform (API `type` reads `standard`, the normal type; the Connect platform profile
at dashboard.stripe.com/connect/registration is not yet completed; no connected accounts exist).

**Cards only in v1:** every Checkout Session and PaymentIntent pins `payment_method_types=[card]`, so all goods money is `source_type=card` and the sub-balance and send checks need only that source type.

Per case:
- **Goods order:** hosted Checkout (`mode=payment`, automatic capture, `automatic_tax`),
  `payment_intent_data`: `transfer_group = cx-order-<orderId>`, `metadata[azoa_rail]=goods`,
  `metadata[azoa_tenant]`, `metadata[azoa_row]`, `statement_descriptor_suffix` = the tenant's product suffix.
- **Auction:** manual-capture PaymentIntent per leading bid with the same metadata and suffix (§12).
- **Memberships:** follow-on.

**Per-product presentation (Escherbridge is MoR).**
- Statement descriptor: Escherbridge's account prefix + per-charge `statement_descriptor_suffix` (e.g.
  `ESCHERBRIDGE* AEVANI`); full descriptor ≤ 22 characters. Checked 2026-11-28 ([statement descriptors](https://docs.stripe.com/get-started/account/statement-descriptors), [Connect descriptors](https://docs.stripe.com/connect/statement-descriptors)): card descriptor = account prefix + `* ` + suffix, total 5-22 characters, prefix 2-10, one prefix per account; suffix via `payment_intent_data.statement_descriptor_suffix` (Checkout) or `statement_descriptor_suffix` (PaymentIntent); an over-long suffix is truncated; disallowed `< > \ ' " *`; Latin only. The account's prefix is `ESCHERBRID` (10), so a suffix is at most **10** characters (`AEVANI`, `GLITXZ` fit). Stripe's merchant-of-record guidance: descriptor, receipt and checkout brand must name the same MoR — consistent with O23. Sub-product registration validates the suffix: ≤ 10 characters for the current prefix, allowed characters only, Latin.
- Receipts: Stripe's automatic receipts are account-level (Escherbridge branding), so they are **disabled**
  for commerce charges (no `receipt_email`) and AZOA sends a per-product receipt naming **Escherbridge, LLC as
  seller of record "for Aevani"/"for Glitxz"**. Checkout branding is account-level; per-session branding
  overrides are **unverified** — fallback is a neutral Escherbridge Checkout page with the product name in
  line items.
- Customer terms: each product's checkout links terms naming Escherbridge, LLC as the contracting party
  (§17).

Hold validity: worst case Visa MIT **4d18h**; `capture_before` is the only authority; no extended or
incremental authorisation and no overcapture (IC+ only).

## 6. Tenant policy

Unchanged from revision 2 (immutable versions, pinned per order, hash chain). Fields: platform fee 800 bps on
item price; shipping to seller; tax never in payee balance; 14-day hold after delivery; 14-day auto-deliver;
affiliate 250 bps, 60-day attribution, exclusions, restore on win; `clawback_after_payout =
net_later_batches`; `dispute_fee_bearer = seller_on_any_loss`; `dispute.evidence_deadline_hours = 96`;
`debt_writeoff_after_days = 180`; affiliate minimum 5000; approval threshold 0 with step-up;
`payee.cooling_off_hours = 72`; order min/max and refund max; tracking required above 10000 for new
sellers. Added:
- `funds.reserve_minor` and `funds.rolling_reserve_bps` (tenant reserve on its sub-balance; floor set by the
  trust tier, §7.2).

A value above the trust-tier ceiling (or a reserve below its floor) is refused at activation. Policy
activation is an `owner` step-up.

## 7. Tenants

### 7.1 Sub-products as holons (one abstraction, no per-product code)

Owner requirement: "we need to abstract the sub product management process accordingly and match it to the
holon conventions". Each product under the broker (Aevani, Glitxz, later others) is a **sub-product** with its
own sub-balance, policy, catalog, capabilities, launch gates and people, managed by **one** command service
(`Services/Commerce/SubProducts/SubProductCommands`) over holons of registered types. "Tenant" elsewhere in
this spec means "sub-product"; every commerce money row's `tenant_id` column is named **`sub_product_id`**
and holds the sub-product holon id. Registration is an Escherbridge operator action; there is no self-serve
onboarding on the broker (O20: outside ventures use their own account).

**Conventions followed (verified at `fcfce4ec`).**
- A holon is `Id, Name, ParentHolonId, UserId` (single owner)`, AssetType, Metadata, PeerHolonIds, IsPublic`
  (`Persistence/SurrealDb/Models/Holon.cs:24-81`).
- Types are opt-in rows in `holon_type_registry` (unique `asset_type`; optional `required_metadata_fields`
  checked present and non-empty), registered by the operator (`Persistence/SurrealDb/Models/HolonType.cs:13-49`;
  enforced in `Managers/HolonManager.cs:734-741`). Domain types are constants plus registry rows in a
  `*HolonTypes` class, as `Services/Lending/LoanHolonTypes.cs:64-94` (`LoanTracker`, `LoanLedgerEntry`) and
  `Services/Governance/ConsumerGovernanceHolonTypes.cs`.
- Reads: owner or `IsPublic` only (`HolonManager.cs:40-41`); `IsPublic` is an allow-list of asset types
  (`:71-81`). Writes: owner only (`:186-187`); a holon hangs only under its owner's holons
  (`Managers/AGENTS.md:263-288` §holon-owned-parent); no parent cycles (`:237-257`).
- Domain-governed types refuse generic mutation: proposals are "immutable outside governance commands"
  (`HolonManager.cs:754-765`; the workflow plan mirror is `Services/Actions/ActionLocalHolonOverlay.cs:96-100`), and the vote of record is a ledger row, not the holon (D39, `:63-69`).
- Composition: `ComposeAsync` walks a readable root's subtree (`HolonManager.cs:496-560`).
- Neutral platform vocabulary (`conductor/tracks/terminology-neutralization-cutover_20260905/spec.md`): type
  names below are platform nouns, never product names.

**The rule that decides the side.** A concept is a **holon** when it is a named, configured thing in a tree —
identity, structure, configuration or reference — that people manage at human rate and whose write
correctness does not move money. It is a **dedicated table** that references holon ids when it is an
append-only money fact, or a row whose correctness depends on CAS, uniqueness, serialisation or a hash chain.
Reason: holon writes are whole-record upserts with no version (`Providers/Stores/Surreal/SurrealHolonStore.cs:128-148`)
and the registry checks only key presence. Where one concept has both parts, the holon is the identity and
the table holds the money-critical state (the D39 split).

| Concept | Side | Holon type / table | Parent | Notes |
|---|---|---|---|---|
| Broker | holon | `CommerceBroker` | root | metadata `stripeAccountId` (not secret), `environment`; one per environment (claim row) |
| Sub-product | holon | `CommerceSubProduct` | broker | metadata are **projections only** (`tenantId`, `slug`, `descriptorSuffix`, `capabilities`, `lifecycle`); the authority for each is a CAS row (G-G) |
| Payee | holon + tables | `CommercePayee` holon (person/entity, `connectedAccountId`) — **belongs to the broker** (O22) | broker | per-sub-product enrolment, eligibility, holds, suspension and the lock are `commerce_payee`, `commerce_connected_account`, `payee_account_lock` rows; `PeerHolonIds` lists the sub-products it sells on (navigation only) |
| Policy version | holon + table | `CommercePolicyVersion` (`version`, `hash`) + `commerce_policy` row (body, hash chain) | sub-product | the row is the authority |
| Catalog item | holon | `CommerceCatalogItem` (`productRef`, `unitMinor`, `taxCode`, `payeeId`) | sub-product | price is frozen into order lines at order time, so last-writer-wins on the holon is safe |
| Partner host | holon | `CommercePartnerHost` (`origin`) | sub-product | unique per sub-product via claim row |
| Launch gate evidence | holon + table | `CommerceLaunchGate` holon (evidence document, navigation) + `sub_product_gate` row (`gate`, `passed`, `recorded_by`, `version`) | sub-product | passage is the row (G-G); the holon is evidence |
| Work (Glitxz) | holon | `CommerceWork` | sub-product | lots reference it; the notary record (follow-on) is an append-only table keyed by the work id |
| Trust tier, lifecycle, tenant mapping, capabilities, switches, gate passage | table | `commerce_tenant_trust`, `sub_product_state` (`state`, `active_policy_version`, `identity_tenant_id`, `capabilities`, `switches`, `version`), `sub_product_gate` | — | CAS-governed authority (G-G) |
| Orders, lines, payments, claims, allocations, earnings, ledger events, refunds, disputes, debt reservations, batches, parts, instructions, lots, bids, holds, sub-balance events, set-offs, send slots, webhook events, foreign objects | table | §9 | — | append-only or CAS-governed money facts; each carries `sub_product_id` |

**Ownership and mutation.** Every commerce holon is owned by the node operator user
(`Services/Admin/NodeOperatorIdentity.cs:6`), so the owned-parent rule keeps the broker tree in one ownership
boundary, and generic holon reads by anyone else answer "not found". `IsPublic` stays false (no commerce type
joins the allow-list). Nobody writes commerce holons except `SubProductCommands`. The guard sits at the **store layer**: a
decorator on `IHolonStore` (`CommerceHolonStoreGuard`) refuses any write (upsert, update, delete, transfer
reservation) of a holon whose current or incoming asset type starts with **`Commerce`** unless the call
carries a `SubProductCommands` write token (an ambient scope created only inside that service). It keys on
the **prefix**, never on the registry, because an operator can deactivate or delete a type
(`Controllers/HolonTypeRegistryController.cs:57-68`). The same check is mirrored in the workflow plan
`Check` (`ActionLocalHolonOverlay.cs:96-100`) so a mutation plan is refused before it runs. Owning the holons
as `NodeOperatorIdentity.UserId` (`Services/Admin/NodeOperatorIdentity.cs:8`, a real login user) is safe
only because of this guard: a workflow or bundle running as the operator still has no token. Write surfaces
with a flow test each: `/api/holons` create, update, interact, move, clone, delete; workflow node handlers
(`ActionLocalMutationService`, `ActionNftHolonLinkService`); MCP `Mcp/Tools/ActionAuthorTool.cs`; bundle
deploy (`Services/Deployments/DeploymentService.cs`, via `IHolonManager`); and direct store callers
(`Managers/AllocationManager.cs:511`, `DappCompositionManager`, `UserNFTService`, `WalletManager`,
`SearchManager`, `Services/Reserve/*` — each either never touches `Commerce*` types or is refused). It authorises
the human through the tenant-authority resolver and `tenant_membership` (§10: configuration -> `owner`,
money -> `finance_approver`; broker-level, payee-at-broker and lifecycle -> Escherbridge operator). The
identity tenant whose `tenant_membership` decides is read from `sub_product_state.identity_tenant_id`, never
from holon metadata. It then writes as the operator identity, recording `acted_by` in an append-only, hash-chained `sub_product_audit`
table. Read views (configuration tree) use `ComposeAsync` on the sub-product holon as the operator, after the
resolver has authorised the human.

**Versioning.** Policy: one `CommercePolicyVersion` holon and one `commerce_policy` row per version; the
active version changes only through the lifecycle fence. Other holons are current-state; their history is
`sub_product_audit`.

**Lifecycle state machine (on the sub-product holon).**

| From | To | Who | Guard |
|---|---|---|---|
| — | `registered` | operator | slug and descriptor-suffix claims won |
| `registered` | `configuring` | owner | — |
| `configuring` | `verifying` | owner | policy drafted; catalog and payees present |
| `verifying` | `test` | system (KYB outcome) | the sub-product's business entity KYB-approved |
| `test` | `live` | owner, then operator countersign | GC1-GC5 gate holons present; switches set per environment |
| `test`, `live` | `frozen` | system or operator | §7.4 conditions |
| `frozen` | previous state | operator | cause cleared; reconciler green |
| any but `offboarded` | `offboarding` -> `offboarded` | operator | §7.5 sequence; terminal |

The machine is defined on the holon type; its **authority** is the `sub_product_state` row (`sub_product_id`,
`state`, `active_policy_version`, `version`), changed only by version CAS with the I11 retry helper. The
holon's `lifecycle` and `activePolicyVersion` metadata are projections written after the CAS; a reconciler
repairs a stale projection. Money paths read the row, never holon metadata.

**Where holons as built cannot give a guarantee commerce needs, and how it is closed.**

| Gap | Why (as built) | Closed by |
|---|---|---|
| G-A no CAS on holon writes | `SurrealHolonStore.UpsertAsync` replaces the record (`:128-148`) | lifecycle and active policy in `sub_product_state` (CAS); holon is a projection |
| G-B no uniqueness beyond `asset_type` / transfer reservation | holon indexes (`Persistence/SurrealDb/Models/Holon.cs`, only `holon_transfer_reservation` unique) | `commerce_claim(kind, environment, key)` unique — kinds `broker`, `slug`, `descriptor_suffix`, `partner_origin`, `gate`, `tenant_id`, `payee_subject` |
| G-C an activated policy must be immutable | an owner upsert can rewrite holon metadata | body and hash in `commerce_policy` (hash chain, I13); commerce-type guard refuses generic edits; reconciler compares holon `hash` with the row |
| G-D registry checks only key presence | `RequiredMetadataFields` present and non-empty (`HolonType.cs:41-44`) | `SubProductCommands` validates typed values; holons carry only ids, slugs and small scalars |
| G-E single owner, no roles on holons | `IsOwnedBy` is `UserId` equality (`HolonManager.cs:34`) | roles from `tenant_membership`, resolved by the commerce command service |
| G-F owner can delete holons | owner-scoped delete (`SurrealHolonStore.cs:168`) | store-layer guard refuses delete; offboarding marks inactive; money rows keep the id |
| **G-G** authority in mutable metadata | the resolver authorises by user id (`Helpers/TenantAuthorityResolver.cs:25,31-36`), so a last-writer-wins `tenantId` field would decide who controls money; `capabilities` and gate holons would be second sources | `sub_product -> identity tenant`, capabilities, switches and gate passage live in CAS rows (`sub_product_state`, `sub_product_gate`, `commerce_claim` for the tenant mapping's uniqueness); holons carry projections. Architecture test: nothing under `Services/Commerce/**` reads `IHolon.Metadata` except the projection writer and the read-view composer |

**Architecture test, restated.** No product name and no sub-product, tenant or holon id literal anywhere in
`Services/Commerce/**`; no switch on a product; asset-type names come only from `CommerceHolonTypes`. Flow
test: **a new sub-product is created as data** — a `CommerceSubProduct` holon through `SubProductCommands`,
with its policy, catalog and payees — and completes the Phase 0a slice with **no deploy, no config key and no
code change**.

### 7.2 Trust tier — now also protecting other tenants

`commerce_tenant_trust` (operator-only): daily charge and payout volume, new payees per day, transfer
velocity, first-payout delay, no same-day pay-in-to-payout, Checkout rate limits, and **a reserve floor and
an exposure cap** (outstanding refundable + disputable captured volume over the last 120 days relative to
sub-balance). On one commingled balance, these ceilings are what stop one product's spike from spending
another product's money, so they are required, not advisory.

### 7.3 Payees (shared connected accounts)

- **One connected account per real person or entity** under Escherbridge, recorded once in
  `commerce_connected_account` (KYB/KYC, AML, `transfers` capability, external-account changes, cooling-off).
  A seller selling on both Aevani and Glitxz has **one** connected account and **two** `commerce_payee` rows,
  one per tenant.
- Identity, AML, capability, cooling-off and external-account holds are **per connected account** (they
  apply in every tenant). Earnings, holds, debt, suspension and netting are **per tenant payee**.
- **Cross-product netting (O22)** is a broker-level operation, off until the broker switch
  `broker.cross_product_setoff` is on (§9.12). A Stripe transfer reversal reverses a specific transfer and
  the ledger attributes it to the sub-product that made that transfer.
- Eligibility at batch build: identity approved; AML `NO_HIT`; `transfers` active and payouts not disabled
  (re-read); past cooling-off; not suspended in this tenant; not on hold. Account Links go only to the payee.
- **Loss attribution for a shared payee (H2).** A connected account that goes negative is collected from
  Escherbridge (`losses.payments = application`). The loss is attributed to the sub-product whose transfer
  or reversal caused the deficit; if ambiguous, split by that payee's outstanding transfers per sub-product
  inside the payout window, post `connect_reserve` / `connect_collection` to each, and hold the payee in every sub-product until
  resolved. Stripe's order with platform liability: debit the seller's bank (`debit_negative_balances`), then a
  `reserve_transaction` on Escherbridge's available balance, then after 180 days a `connect_collection_transfer`.
- **Per-product views do not leak.** A sub-product sees its own enrolment and "held: identity" or "held:
  account" only. The cause of an account-level hold, holds caused by another sub-product, and the payee
  holon's `PeerHolonIds` (which sub-products the seller sells on) are operator-only.

### 7.4 Freezes

A tenant is **frozen** (no sends, no refunds beyond its sub-balance, Checkout still allowed only if the
operator chooses) when: its sub-balance is negative (§9.11); its exposure exceeds the tier cap; the
integrity reconciler fails for it; or the operator freezes it. A frozen tenant never draws on another
tenant's funds. The node-level circuit (§9.11) opens when Stripe's balance cannot cover the sum of tenant
sub-balances; it freezes **all** goods sends.

### 7.5 Offboarding a tenant

Switches off -> cancel holds and unsent batches -> drain in-flight instructions by find-first -> settle the
sub-balance (refund window and dispute window run out; residual paid to the tenant's payees or retained per
the operator's agreement) -> ledger retained read-only.

## 8. Credentials and webhooks

### 8.1 Credentials

The Escherbridge account's keys stay in **node configuration** as today. Commerce uses a **separate
restricted key on the same account** (`Commerce:Stripe:{environment}:RestrictedKey`), with Checkout,
PaymentIntents, Refunds, Transfers, Transfer Reversals, Accounts/Account Links, Disputes write and Balance,
Balance Transactions, Charges, Events, Payouts, Tax read; no `webhook_write`, no Billing. The unit rail keeps
its own key. Two keys on one account keep the rails' blast radii and revocation separate and keep "commerce
cannot resolve unit-rail `FiatOptions` keys" true. Never tag either key as an agent key. Idle-key limitation
(180 days without transfers/payouts) is checked daily by a health probe.

Restored for the **node** key and secrets (dropped with the per-tenant ones in the first rev 3 commit):
- the key's environment prefix must match its slot (`rk_test_` in `Commerce:Stripe:test`, `rk_live_` in
  `live`), checked at boot and on every resolve; `sk_` refused;
- a **revoked-key breaker**: a 401/403 with the commerce key or a signature failure burst on an endpoint
  opens the node goods circuit (no retry storm) and alerts the operator;
- a **rotation runbook** (RUNBOOK §commerce-keys, written in Phase 0a-i): create the new restricted key in
  the Dashboard, set it beside the old as `RestrictedKeyNext`, deploy, verify, promote, revoke the old; for
  webhook secrets roll in the Dashboard (two signatures for up to 7 days) and keep current + previous in
  config during the overlap.

Removed for v1 (moved to the BYO track): per-tenant envelope encryption and KEK, rotation per tenant, two
restricted keys per tenant, key-prefix-per-tenant checks, the global unique `(environment,
stripe_account_id)` index, the per-tenant revoked-key circuit breaker.

### 8.2 Redaction and sentinel

Value-pattern redaction (on main) covers `rk_`, `sk_`, `whsec_`, `client_secret`. Stripe client request
logging banned. Sentinel test runs the 0a slice with sentinel key values and greps every sink.

### 8.3 Webhook endpoints: one account, two endpoints

The account already has one endpoint (unit rail, all events). Commerce adds its own endpoints at
`/api/commerce/webhooks/stripe/{account|connect}`: an **account** endpoint and a **Connect** endpoint
(`connect=true`), each with its own secret. Checked 2026-11-28 ([Connect webhooks](https://docs.stripe.com/connect/webhooks)): **two endpoints are required**. Connected-account events (v1 `account.updated`, connected `payout.*`) arrive only on an endpoint created with `connect: true`; SC&T payments, refunds and disputes "exist on your platform account, so their events use the Your account scope"; `transfer.*` is platform scope by inference (not named). Connect events carry `account`. `capability.updated` scope: **unverified**. So commerce has both an account and a Connect endpoint. They subscribe only to the event types commerce handles (checkout, payment
intent, charge, refund, dispute, transfer, payout, `account.*` and `account.external_account.*` for
connected accounts, `charge.expired`), with its own signing secret in node config. Stripe delivers an event
to every endpoint subscribed to it, so **both endpoints receive goods events, and the unit endpoint receives
everything**. That is accepted: each rail ignores objects it did not create (I16). This keeps the unit
controller untouched and the rails uncoupled — no shared front door, no router that knows both rails.

Recommendation recorded for the operator (not a code change): narrow the unit endpoint's subscription to the
event types the unit rail handles, to cut noise. 16-endpoint cap is not a concern (at most 4 of 16). Phase 0a-i lists the account's existing endpoints and records the topology in RUNBOOK.

### 8.4 Routing on the commerce endpoint

1. Verify with the commerce secret only. Wrong `livemode` (live endpoints also receive test events) ->
   `ignored_wrong_mode`, 2xx, no alarm.
2. Inbox unique `(environment, stripe_event_id)`; duplicate = 2xx no-op.
3. **Resolve ownership by re-fetch + own row (I16):** re-fetch the object with the commerce key; find the AZOA
   row by Stripe id (payment by PI/charge, refund by refund id or charge, dispute by charge, transfer by
   transfer id, payee by connected account). The row gives tenant and environment.
4. **No row -> foreign -> quarantine:** `quarantined_foreign` with object type, id and the metadata hints,
   2xx, counted per day. Sources: Dashboard-created charges, unit-rail objects (`azoa_intent_id` metadata,
   `azoa-payout-*` groups), Glitxz's legacy flow if it ever runs on this account, anything else. A
   Dashboard **refund or dispute on an AZOA charge is not foreign** — it resolves through the charge's row.
   A quarantined object whose hints claim `azoa_rail=goods` raises an alert (possible lost claim; find-first).
5. Ordering never assumed; monotone CAS transitions.
6. **Reconciler:** `GET /v1/events` since the cursor (platform) plus per connected account; 30-day
   retention -> a cursor older than 25 days triggers a find-first sweep over open claims.
7. Operator replay route.

**Coexistence rule (B1, chosen: the unit handler ignores goods-owned objects).** A neutral interface
`IStripeObjectOwnership` in `Providers/Stripe/**` answers, for a Stripe object id (charge, PaymentIntent,
refund, dispute, transfer), whether **commerce has a row that created it** — from commerce's own rows (I16),
never from metadata. Commerce implements it; the unit rail consumes only the interface. `FiatReversalEventHandler`
(`ApplyRefundAsync`, `ApplyDisputeAsync`) asks it before upserting: goods-owned -> `Ignored`, no
`fiat_reversal` row; everything else unchanged, so Dashboard refunds on **unit** charges still land as
`Unmatched` for the operator's books. This is a deliberate, small change to `Services/Fiat/Reversal/**`, owned
by its own slice (P0a-i-s5); the unit controller and inbox stay untouched. Rejected alternative: keep the
`Unmatched` rows and hide them from unit queues (leaves two books describing one refund).

**Spoof-proofing:** goods objects never set `client_reference_id` or `metadata[azoa_intent_id]` (the unit
inbox's correlation keys, `StripeWebhookInbox.cs:378-383`); unit objects never set `azoa_rail=goods`
(architecture test). Flow tests: every goods event type delivered to the **unit** endpoint changes no unit-rail
row; a Dashboard-created Checkout Session carrying a **real unit intent id** in `client_reference_id` is not
treated as goods and is handled by the unit rail exactly as today.

**Dashboard access (O25).** Only the owner, with two-factor, may create charges or refunds in the
Escherbridge Dashboard; all other access is read-only or removed. Dashboard-created charges are quarantined;
Dashboard refunds on AZOA charges resolve to their order and post to its sub-balance. Restricting team access
is an owner action and gate GC1.

## 9. Data model

All money rows: `tenant_id`, `environment`, `*_minor` with `ASSERT >= 0` and upper bounds, `currency =
'USD'`, checked arithmetic.

| Table | Key fields | Uniqueness / guarantee |
|---|---|---|
| `commerce_tenant` | tenant_id, capabilities, descriptor_suffix, active_policy_version, frozen, switches | unique tenant_id; unique descriptor_suffix |
| `commerce_tenant_trust` | tenant_id, tier, ceilings, reserve_floor_minor, exposure_cap | unique tenant_id |
| `commerce_tenant_role` | tenant_id, user_id, role (`support`) | `owner`/`finance_approver` live in `tenant_membership` |
| `commerce_policy` | tenant_id, version, json, hash, prev_hash | unique (tenant_id, version) |
| `commerce_catalog_item` | tenant_id, environment, product_ref, payee_id, unit_minor, tax_code | unique (tenant_id, environment, product_ref) |
| `commerce_connected_account` | environment, stripe_account_id, subject (person/entity), identity_status, capability_status, payable_after, hold | unique (environment, stripe_account_id); unique (environment, subject) |
| `commerce_payee` | tenant_id, environment, kind, connected_account_id, status | unique (tenant_id, environment, kind, connected_account_id) |
| `commerce_order` / `_line` | as revision 2 (request_key + hash, pinned policy, buyer-only delivered) | as revision 2 |
| `commerce_payment_claim`, `commerce_payment` | as revision 2 plus `balance_transaction_id`, `available_on`, `fee_minor` | unique (environment, stripe_payment_intent_id) |
| `commerce_allocation` | party (`payee|platform|affiliate|tax|processor_fee|royalty`) | sum == captured |
| `commerce_earning`, `commerce_ledger_event` | as revision 2 (earning- and payee-scope uniqueness, hash chain) | |
| `affiliate_commission`, `affiliate_attribution` | as revision 2 | |
| `commerce_refund`, `_allocation`, `commerce_dispute` | as revision 2 | |
| `debt_reservation` | as revision 2 | |
| `tenant_funds_event` | tenant_id, environment, source_type, kind (`charge_pending|charge_available|refund|dispute_withdrawn|dispute_reinstated|fee|transfer_out|reversal_in|reserve_hold|reserve_release|operator_adjust`), amount_minor (signed), stripe_ref, prev_hash, hash | unique (tenant_id, environment, kind, stripe_ref); hash chain per tenant |
| `tenant_funds` | tenant_id, environment, version | the I10 last lock; sends and refunds CAS here |
| `payout_batch`, `payout_batch_part`, `payout_instruction` | as revision 2 (≤ 50 lines / 64 KiB per approved part) | |
| `node_send_slot` | environment, holder, reserved_minor, version | one row per environment: serialises goods sends against the shared balance |
| `stripe_foreign_object` | environment, object_type, stripe_id, hints, first_seen, count | quarantine (§8.4) |
| `auction_lot`, `open_lot`, `auction_bid`, `auction_hold` | as revision 2 | |
| `commerce_webhook_event` | environment, stripe_event_id, status | unique (environment, stripe_event_id) |

Removed versus revision 2: `commerce_stripe_credential`, `commerce_webhook_endpoint`,
`commerce_tenant_gate.GC0`, per-tenant `tenant_send_slot` (replaced by `tenant_funds` + `node_send_slot`).

### 9.1-9.10 (unchanged from revision 2 except as noted)

- **9.1 Ledger events** and **9.2 largest-remainder rounding** (residual to the tenant, commission floored,
  `processor_fee` borne by the tenant) — unchanged.
- **9.3 Refunds** — unchanged, plus: Stripe pays refunds from the account's **available** balance, so the
  check is against the sub-product's **available** sub-balance minus reserve, not its total. If it is short
  because its money is still pending (O26), the refund goes out at once. Stripe pays every refund from the shared **available** balance regardless
  ("Refunds use your available Stripe balance (not including pending amounts)", [refunds](https://docs.stripe.com/refunds)),
  so the advance is a **ledger attribution**: a `refund_advance` booked against Escherbridge's earmarked share, booked as the sub-product's debt to Escherbridge and repaid automatically
  when its funds become available, up to `funds.refund_advance_cap_minor` (outstanding advances per
  sub-product); above the cap the refund waits (`refund.status = awaiting_funds`) and goes when funds clear.
  A refund that would exceed the sub-product's total (pending + available) refuses unless the operator
  approves it. If the whole account is short, a card refund sits `pending` and fails with
  `insufficient_funds` after 45 days (`refund.failed`) ([Connect charges](https://docs.stripe.com/connect/charges));
  non-card refunds fail outright, another reason for cards only in v1. Stripe `pending` refunds (balance short)
  now mean the **whole account** is short — node circuit opens.
- **9.4 Disputes** — sellers own the dispute: notified at once, evidence through the tenant by the policy
  deadline, earnings reversed while open; Escherbridge (as account holder) submits the evidence. Fees on the
  tenant's loss account while open; on **lost for any reason** both fees become the seller(s)' debt by share;
  on won the tenant keeps the received fee and Stripe returns the countered fee. Funds movements also post
  `dispute_withdrawn` / `dispute_reinstated` / `fee` to the tenant's sub-balance.
- **9.5 Unrecoverable debt** — unchanged (tenant absorbs after 180 days; seller suspended in that tenant).
- **9.6 Fulfilment** — unchanged.
- **9.7 Debt reservation protocol** — unchanged; reversal proceeds post `reversal_in` to the tenant that
  made the transfer.
- **9.8 Payout batches** — unchanged approval contract (JCS/SHA3-256, parts ≤ 50 lines / 64 KiB, each part
  held until its own approval, send re-derives the digest). Send changes: (a) claim `node_send_slot`; (b)
  CAS `tenant_funds`; (c) **tenant check**: tenant cleared sub-balance (card source, `available`) −
  part total ≥ tenant reserve; (d) **node check — the one formula used everywhere** (send, refund advance, `broker.withdraw`):
  `available.card − connect_reserved − amount ≥ node_reserve + Σ all goods sub-balances (the sender's at its
  post-send value) + unit-rail published liability + Escherbridge earmarked share`. The unit-rail liability
  comes from `IUnitRailPublishedLiability` (neutral interface in `Providers/Stripe/**`, implemented by the
  unit rail in Phase 3). **Until it exists (Phases 0a-2), sends refuse unless
  `Commerce:UnitLiabilityCeilingMinor` is set** to a conservative operator-chosen ceiling, which stands in
  for the term; (e) per instruction as revision 2; post `transfer_out` in the same transaction as
  `transferred`.
- **9.9 Timers** and **9.10 integrity reconciler** — unchanged, plus §9.11.

### 9.11 Tenant sub-balances and node reconciliation (new)

Stripe holds **one** balance for Escherbridge. AZOA keeps a ledger-enforced sub-balance per `(tenant,
environment, source_type)` from `tenant_funds_event`:
Full kind list (amounts in minor units, signed; each names its Stripe balance transaction or AZOA row):
- **In:** `charge_pending` at `paid` (gross), `charge_available` (pending -> available at `available_on`),
  `dispute_reinstated`, `dispute_fee_returned` (countered fee on a win), `reversal_in`, `refund_failed_return`
  (a failed refund's money comes back), `setoff_credit`, `setoff_reversal_credit`, `refund_advance_repaid`
  (to Escherbridge, out of this sub-product: see Out).
- **Out:** `processor_fee` (from the balance transaction), `refund`, `refund_advance` (in as a liability:
  the refund leaves; the advance is debt), `dispute_withdrawn`, `dispute_fee`, `transfer_out`, `setoff_debit`,
  `setoff_reversal_debit`, `connect_reserve` (Stripe's `reserve_transaction` on the platform balance while a payee account is negative),
  `connect_collection` (`connect_collection_transfer` after 180 days negative; [account balances](https://docs.stripe.com/connect/account-balances)),
  `tax_liability` (tax collected moves to Escherbridge's tax liability), `refund_advance_repaid`.
- **Reserve:** `reserve_hold` / `reserve_release`.
- **Rounding:** `rounding_residue` (the largest-remainder residual that the platform party keeps).
- **Operator:** `operator_adjust` (named reason, operator step-up).
- **Cleared** = available − reserve − outstanding `refund_advance`. Only cleared funds are spendable.

**Node reconciliation (daily, and incrementally before every send part).** `GET /v1/balance` has no
per-product breakdown, so the equality is proven from **balance transactions**: every balance transaction
(`GET /v1/balance_transactions` by `available_on`, card source) must map to **exactly one owner** — a goods
sub-product (via the AZOA row for its source object), the unit rail (via `IStripeObjectOwnership` = not goods
and a unit row), or Escherbridge's own share (fees, withdrawals, operator adjustments). `reserve_transaction` and
`connect_collection_transfer` map to the sub-product by the §7.3 attribution rule. An **unmapped**
transaction is a mismatch. Then per `available`/`pending`: `Σ goods sub-balances + unit-rail liability +
Escherbridge share == Stripe balance`.
**Who is frozen:** an unmapped transaction opens the **node goods circuit** (all goods sends stop) until it
is attributed; once attributed to a sub-product, only that sub-product stays frozen until its books agree; a
unit-rail attribution is handed to the unit rail's operator queue and unfreezes goods. The goods side computes `Σ tenant sub-balances` and requires `Stripe available − Σ goods
sub-balances ≥ node reserve`; the residual ("everything else") must equal the unit rail's published float
liability plus Escherbridge's own share. The comparison lives in a neutral node-treasury check
(`Services/Treasury/StripeBalanceCheck`) that reads each rail's published total through an interface in
`Providers/Stripe/**`; neither rail reads the other's ledger. Mismatch opens the **node circuit** (all goods
sends stop) and alerts the operator.

**Negative sub-balance:** when A's refunds/disputes exceed A's funds, Stripe debits the shared balance
(and, with `debit_negative_balances = true`, Escherbridge's bank). A's sub-balance goes negative, A is frozen
(§7.4), the shortfall is booked as **tenant debt to Escherbridge** (`operator_adjust`), recovered first from
A's next pay-ins; it never touches B's sub-balance. Write-off of tenant debt is an operator decision.

**Escherbridge payouts are manual (O21).** Nothing leaves the Stripe balance automatically. Escherbridge
withdraws only its own share by an operator action (`broker.withdraw`, Escherbridge operator step-up) that
the treasury check bounds: withdrawal ≤ Stripe available − Σ sub-product sub-balances − unit-rail liability −
node reserve. Switching the **live** account's payout schedule to manual is an owner action in the Stripe
Dashboard and gate GC2 (Balance Settings has `payments.payouts.schedule.interval = manual`, but whether that API
applies to a platform's **own** account is **unverified**, so the Dashboard is the path;
[payout schedule](https://docs.stripe.com/connect/manage-payout-schedule); "Automatic payouts can interfere with transfers
that don't have a defined source_transaction"); the **test** account is switched too so tests match. Goods sends still refuse if
the balance is ever short (defence if the schedule is changed back).

### 9.12 Cross-product set-off (O22)

A seller's nettable debt on sub-product A may be recovered from their payable on sub-product B under the same
broker. It is a broker-level operation, run by the batch builder for B:
- Two explicit ledger events in one transaction, each naming both sub-products and the set-off id:
  `setoff_out` on the seller's B payable (−x) and `setoff_in` on the seller's A debt (`debt_settled` −x with
  reason `cross_product_setoff`); and two sub-balance events: B's `transfer_out`-like `setoff_debit` (−x) and
  A's `setoff_credit` (+x). Unique `(setoff_id)`; idempotent by key `setoff:<debtEventId>:<batchPartId>`.
- x ≤ min(A's nettable debt for that seller, B's payable to that seller). **Only that seller's own earnings
  move**; product B's money never covers A's loss otherwise, and no other seller is touched.
- Visible in both products' books and on the seller's statement as one set-off line.
- Reserved debt (§9.7) is never set off. A disputed or held B earning is not payable, so not set off.
- **In the signed digest:** each set-off is a line in B's batch part (`{lineId, payee, kind: "setoff",
  creditorSubProduct: A, net: −x}`) inside the JCS canonical detail, so B's `finance_approver` signs it. A's
  books only gain; A's `finance_approver` is notified and sees `setoff_in` in A's statement but does not sign.
- **Race with write-off:** set-off and write-off both CAS the debt row; write-off wins only if no set-off
  claim holds it. Recovering a debt already written off is its own kind (`debt_recovered_after_writeoff`),
  credited to the sub-product that absorbed it.
- **Undo (O24):** if the B earning that funded a set-off is later refunded or disputed, the set-off is
  **reversed**: `setoff_reversal_debit` on A, `setoff_reversal_credit` on B, A's original seller debt is
  reopened (nettable again). B's resulting seller loss is never left on B for A's debt. Unique per
  `(setoff_id, cause)`; idempotent.
- Broker policy switch `broker.cross_product_setoff`, **off** until every sub-product's seller agreement
  carries the set-off clause. **Owner/legal duty:** Aevani's Vendor Agreement and the Glitxz artist terms
  need the cross-product set-off clause before the switch is turned on; switching it on is an operator
  action recording the clause versions as evidence.
- Flow tests: debt on A recovered from B's batch, both books and the statement show it; switch off -> no
  set-off; set-off never exceeds B's payable to that seller; replay after a crash sets off once; B's funding
  earning refunded -> set-off reversed, A reimburses B, A's debt reopens; write-off racing set-off with a
  provoked write conflict -> exactly one applies.

## 10. Authority: human roles, step-up, delegation seam

Unchanged from revision 2 with the identity contract:
- Roles in `tenant_membership`: `owner`, `finance_approver`, `member`; owner does not imply approver; an API
  key never satisfies a step-up. Commerce adds `support`.
- Step-up takes `subjectTenant` + `requiredRole`; commerce passes the full canonical detail; the guard computes
  SHA3-256 over RFC 8785 JCS; the executing step re-derives it. Conformance: the shared C#/TS vectors.
- **Rule:** money approvals (payout batch part, refund above a delegate's cap) need `finance_approver`;
  configuration and trust changes (policy activation, switches and gates, payee add and payout-account
  change, partner hosts, grant and cap changes, capability enablement) need `owner`. The "Stripe credentials
  and webhook endpoints" row is removed for v1 (they are node config, changed by the node operator).
- **Node-operator actions** (new, outside tenant roles): tenant registration, trust tier, reserve floors,
  freezes, operator refund approval past a sub-balance, tenant-debt write-off, Escherbridge payout setting.
  Each needs a step-up by an Escherbridge operator principal; recorded in an operator audit chain.
- Delegation: grant schema canonical in the managed-tenant-delegation track spec §5 (AZOA PR #19). Node
  operator is Escherbridge, separate from OverseasGenAI; in v1 a managing tenant runs only ordinary payments
  and refunds to client-approved payees; caps per approved workflow and per client grant (lower wins) plus a
  node-set daily ceiling per manager tenant. Cumulative refund cap, no delegate refund of transferred
  earnings, AI-agent class read + draft only, delegates see identity status only.

## 11. Public API and SDK

Unchanged from revision 2 (hosted Checkout, exact-origin https partner hosts — not the `returnUrl` rule —
session looked up by stored id with amount/currency/livemode assertions, buyer-only delivered, SDK
safe-integer amounts), plus: Checkout success page and AZOA receipt show the product name **and**
"Escherbridge, LLC" as seller of record.

## 12. Glitxz auctions (single bidders)

Unchanged from revision 2: `open_lot` claim row; soft close capped by `hard_end_at`; holds sized bid + max
premium; losing holds released at outbid and hammer; second-chance by fresh authorisation; 96 h default
lots with `reauth_required` for opt-in longer lots (O16); `charge.expired`; shill refusal and hashed card
fingerprint flagging (detection, not prevention). Additions: each hold carries the Glitxz descriptor suffix
and goods metadata; a captured hold posts `charge_pending` to Glitxz's sub-balance; held (uncaptured)
amounts are not in any sub-balance.

POD (artist + platform, O13) and Glitxz-only royalties as revision 2.

## 13. Migration

- **Aevani:** no live orders; sellers and affiliates onboard as connected accounts of **Escherbridge**.
- **Glitxz:** today's live flow runs on Glitxz's existing Stripe setup (not re-verified here). New lots open
  on Escherbridge; legacy lots finish on the legacy path. **Adopting a legacy lot is no longer possible**
  (a PaymentIntent cannot move between Stripe accounts) unless the legacy flow already runs on the
  Escherbridge account, in which case its objects are quarantined foreign objects until adopted per lot by
  the owner. Artists re-onboard under Escherbridge; connected accounts do not transfer between platforms.
- Memberships stay on Glitxz until their follow-on.

## 14. Identity

Unchanged: Identomat KYB for sellers, KYC for affiliates at first payout, AML via `Effective`. Identity is now
held per connected account (§7.3), so a seller verifies once across products.

## 15. Two rails on one Stripe account; launch gates

Both rails use the Escherbridge account. Separation holds by: separate restricted keys; separate webhook
endpoints and secrets; separate inboxes; I16 ownership (each rail acts only on objects it has a row for); a
neutral `Providers/Stripe/**`; and the node treasury check as the only place that sees both totals, through
interfaces. Architecture test: commerce references neither `Providers/Fiat/**`, `Services/Fiat/**`,
`IValueRailProvider`, custody nor reserve types; the unit rail never references `Services/Commerce`;
`Services/Treasury` references only the published-total interfaces.

Launch gates (per tenant unless noted; recorded by the node operator):
- **GC1** (node, once) Connect platform profile completed (dashboard.stripe.com/connect/registration) and Stripe
  support has confirmed the account is enabled as a Connect platform; Dashboard team access restricted to the owner with two-factor for charges/refunds (O25); commerce
  live restricted key in node config with prefix check; commerce live endpoint verified with a
  signed test event; unit-rail coexistence test green against the live subscription list.
- **GC2** money switches on; tenant reserve and node reserve set; **Escherbridge live payout schedule set to manual in the Dashboard** (O21);
  policy reviewed; trust tier set.
- **GC3** every phase's `/security-review` PASS; live drill.
- **GC4** payee KYB/KYC, AML, capability and cooling-off gates failing closed.
- **GC5** regulatory sign-offs (§17) recorded, including the broker review and **written confirmation by the
  owner / counsel that Aevani and Glitxz are divisions of Escherbridge, LLC** (O23; not a blocker for test mode).

The GC0 "third party operating a tenant's account" gate is removed for v1 (AZOA operates its own operator's
account); it moves to the BYO track.

## 16. Tax

Checked 2026-11-28 ([tax for marketplaces](https://docs.stripe.com/tax/tax-for-marketplaces), [tax for platforms](https://docs.stripe.com/tax/tax-for-platforms)): a marketplace follows the standard guide on its own account and "withhold[s] the collected tax amount from payouts to connected accounts"; transfers exclude the Session's tax total. Stripe Tax calculates and collects only where the business is registered; registration and filing are Escherbridge's. The Checkout `automatic_tax.liability` value for this case: **unverified**. PaymentIntents need the Tax Calculation API, with tax transactions and refunds accounted by AZOA; dispute handling: **unverified**
Stripe Tax on the Escherbridge account: `automatic_tax` on Checkout; Tax Calculation API at capture for
auctions. **Registrations, nexus and marketplace-facilitator obligations are Escherbridge's, across all
first-party products combined** (nexus thresholds aggregate across products). Stripe does not adjust tax to
the captured amount or reverse tax on disputes; those are Escherbridge's duties. Product tax codes per
catalog item. Tax never enters a payee or tenant sub-balance; it is posted to an Escherbridge tax liability.

## 17. Regulatory flags (flags, not advice)

- **Broker / payment-facilitator-like role:** Escherbridge accepts payments as MoR for several businesses
  and pays third-party sellers. Counsel to confirm this is a marketplace model Stripe's terms and card-network
  rules allow for Escherbridge's account, and that each product is a business line of Escherbridge rather
  than a separate merchant. Owner answer (O23): they are divisions/brands of Escherbridge, LLC; written
  confirmation is a GC5 line.
- **Commingling:** several products' funds sit in one Stripe balance; sub-balances are a ledger control, not
  legal segregation. Counsel on whether any product's funds must be held separately.
- **Money transmission:** funds are received by Escherbridge and paid to sellers; marketplace exemptions
  (agent-of-payee) need confirming per state.
- **Customer contract:** the buyer contracts with Escherbridge, LLC (seller of record) for each product;
  terms, refund policy and chargeback liability flow from that.
- **Tax:** marketplace facilitator registration as Escherbridge.
- **Securities:** POD owner share and group ownership remain counsel-gated follow-ons.
- **1099-K / 1099-NEC:** Escherbridge files for all connected accounts via Stripe Connect.

## 18. Out of scope and follow-on tracks

Out of scope: custody, non-USD, ownership trading, tax computation, clawback invoices, embedded Checkout,
buyer KYC, extended/incremental authorisation and overcapture.

| Track | Contents | Trigger |
|---|---|---|
| `commerce-byo-stripe-account` | Outside ventures as their own MoR: tenant-scoped restricted keys with envelope/KEK custody (former O15), per-tenant webhook endpoints and 16-endpoint cap, third-party-operation legal gate with the Stripe App fallback, tenant circuit breaker. Starting point: [`byo-stripe-account.md`](byo-stripe-account.md) | first outside venture ready to take payments (O20) |
| `commerce-group-bids` | group bids, cover window | single-bidder auctions live 30 days |
| `commerce-notary-record` | signed ownership record | securities counsel opinion |
| `commerce-pod-owner-share` | O13 switch | counsel + notary |
| `commerce-memberships` | Billing subscriptions | Glitxz asks |
| `commerce-delegated-admin` | delegation beyond the seam | delegation grant model lands |

## 19. Review findings not adopted

Revision 2's table (§19 at `7d9d4e35`) stands for findings still relevant. Findings now moot under D57 (carried to the BYO
track): security B1 (KEK), B4 (two keys per tenant), B5/B6 (tenant key rotation/revocation), A1 (one
account two tenants), A3/A4 (per-tenant endpoints), Stripe #2 (`webhook_write`), the endpoint cap, and the
GC0 legal question. Security A4's environment partition and C9's send serialisation are kept and widened
(§9.11).
