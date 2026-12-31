---
type: spec
track_id: marketplace-commerce_20261128
title: "Marketplace commerce: card checkout, order splits, refunds, disputes and payouts for first-party products"
status: pending
supersedes_decision: D45
decision: D56, D57, D58, D59
revision: 5.1 (2026-11-30, rev 5 plus review fixes C1, C2, H1-H4, M1-M4, L1-L2; rev 5 = owner decisions O31-O38: who uses which mode, AZOA-only Stripe access, ArdaNova, Stripe-managed losses, partner-brought seller payout accounts)
revision_history: "4 (2026-11-29, two credential modes: Escherbridge broker account or the tenant's own Stripe keys)"
supersedes_doc: byo-stripe-account.md
---

# Track Specification: Marketplace commerce

## 1. Goal

AZOA takes card payments for goods for the node operator's first-party products, splits each order between
sellers/artists, the product (the tenant) and affiliates, handles refunds and disputes, and pays out. First
two tenants: **Aevani** (multi-seller goods store) and **Glitxz** (timed art auctions; print on demand is handled by Shopify, outside this track — O30).

**Revision 3 (D57):** there is **one Stripe platform account, Escherbridge, LLC's**, owned by the node
operator. It takes every card payment for Aevani and Glitxz and pays their sellers, artists and affiliates as
connected accounts under it. Each product is a **tenant of the ledger**, not a Stripe account. This reverses
O2 (tenant keeps its own Stripe account) as the **default** for first-party products.

**Revision 4 (O27, D58):** every tenant (sub-product) chooses, per environment, one of two **credential
modes**, and both are in this track:
- **broker mode** — AZOA acts on the tenant's behalf on the Escherbridge account; Escherbridge is merchant of
  record; the tenant has a sub-balance on the node ledger. This is revision 3, unchanged, and stays the
  default for first-party products (that half of D57 stands).
- **own-keys mode** — the tenant registers its own Stripe restricted keys and webhook secrets; the tenant's
  own Stripe account takes the payment and the tenant is its own merchant of record.

The mode is recorded on the tenant's durable **credential binding** row (`commerce_credential_binding`), and
every command resolves its credentials from that row through one seam (§8.0), never from ambient config. The
own-keys design parked in [`byo-stripe-account.md`](byo-stripe-account.md) (now superseded) is folded back in
as §8.5-§8.8, reconciled with revision 3. **§20 is the by-mode matrix**: per section, what differs by mode and
what is identical. The follow-on track `commerce-byo-stripe-account` is withdrawn.

**Revision 5 (2026-11-30, O31-O38, D59):** who uses which mode is now decided. A **separate legal entity must
use own-keys** for now; Aevani, Glitxz, ArdaNova and AZOA itself are not separate entities, so **all current
partners are broker mode** (former plan Q1 closed). Aevani and Glitxz reach Stripe **only through AZOA**;
their removed direct-to-Stripe code is the behavioural reference for the AZOA route (§3.4). **ArdaNova is a
broker partner from Phase 0a-i** (§21). Own-keys partners are invoiced for metered usage and need not be
Connect platforms (former Q2, Q3 closed). Stripe carries connected-account losses (§5, §7.3). Partner-brought
sellers get payout accounts as commerce payees on the goods rail, never by re-keying the unit rail's
per-person payout account (§7.3b). Rev 5 assumptions: §22.

**Revision 5.1 (2026-11-30, critic review of rev 5):** Phase 0a-i's Stripe move is directory-only and the
namespace rename belongs to the join slice; the F-R5-1 slice is gated on ArdaNova AN-1 and the tenant projection
gains `statusMessage`; a partner-created payee stays `invited` until the seller accepts that relationship (§7.3b);
refused reversals post the distinct kind `reversal_shortfall` and hold only the causing sub-product; payee
uniqueness is `(binding_id, subject, kind)`; the key-compromise resume rule is promoted to owner decision O35a
(plan Q4); gate GC5 now covers securities-like sales on broker bindings (§15). Days unchanged (116).

**Vocabulary (O28).** Escherbridge is the organisation that owns this AZOA node and its Stripe platform
account. An **AZOA partner** is an integrating platform (Aevani, Glitxz, others); in this spec a partner is a
**sub-product** — the `CommerceSubProduct` holon and the `sub_product_id` on every money row. "Tenant" in
earlier text, and in rev 4 sections written before O28, means the same thing; it is not a separate concept.
Code names stay `SubProduct`; prose from O28 on says "partner". A partner's **sellers** are **payees**; each
payee has one **connected account** per Stripe platform account it is paid on (§7.3, §7.3a). The identity
tenant (`tenant_membership`, `sub_product_state.identity_tenant_id`) is a different thing and keeps its name.

**Stripe facts.** Each Stripe behaviour this revision relies on is marked "verified 2026-11-29 (URL)" or
"unverified". Revision 3's "checked 2026-11-28" marks stand as written and were not re-checked.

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
| O7 | Tenants are provisioned dynamically; a tenant may be administered by another under a delegation grant | §7, §10. Registration is an Escherbridge operator action in both modes; an own-keys tenant's `owner` binds its keys (§8.6) |
| O8 | Unrecoverable seller debt: tenant absorbs after N days (default 180) and the seller is suspended | §9.5 |
| O9 | Capture failure: group cover window (follow-on); single winners get a second-chance offer | §12.3 |
| O10, O17, O18 | **Sellers own the dispute.** Lost for any reason: both Stripe fees (received, countered) become the seller(s)' debt by allocation share; won: tenant keeps the non-returnable received fee, Stripe returns the countered fee; fees sit on the tenant's loss account while open | §9.4 |
| O11 | Tax v1: Stripe Tax on the Stripe account — now **Escherbridge's** registrations (O19) | §16 |
| O12 | Affiliates KYC at first payout | §6, §14 |
| O13 | POD owner share not computed before counsel | §12.5 |
| O14 | Delegate refunds alone only up to a per-grant cap, cumulative | §10.4 |
| O15 | Commerce KEK in a sealed Railway variable behind an `IKeyWrapper` seam — moot in revision 3, **revived by O27**: own-keys mode stores per-tenant secrets | §8.5 |
| O16 | 96 h continuous-hold lots, ≤ 6 h total soft-close extension; longer lots opt-in via re-authorisation | §12.1, §12.4 |
| **O19** | "i would like to use my escherbidge account as the main broker": **Escherbridge, LLC's Stripe account is the one platform account** for first-party products; Escherbridge is merchant of record for each | §1, §5, §8, D57 |
| **O20** | First-party products (Aevani, Glitxz) run on the broker; **outside ventures bring their own Stripe account** and stay their own MoR — ~~a later follow-on track~~; **since O27 this is own-keys mode, in this track**. Whether a separate legal entity may use broker mode was plan Q1 — *closed by O31 (rev 5): no, it must use own-keys* | §8.5, §20 |

| **O21** | Escherbridge switches to **manual payouts**: nothing leaves the Stripe balance automatically; Escherbridge withdraws only its own share through an operator action bounded by the treasury check. Switching the live account's schedule is an owner action in the Stripe Dashboard and a launch gate (GC2); the test account is switched too so tests match | §9.11, §15 |
| **O22** | **Net seller debt across products**: a seller's debt on one sub-product may be recovered from their earnings on another under the same broker, as a broker-level operation; off until every sub-product's seller agreement carries a set-off clause | §7.3, §9.12 |

| **O23** | Aevani and Glitxz are **divisions/brands of Escherbridge, LLC**, not separate legal entities; the broker model stands. Written confirmation by the owner / counsel is a launch-gate line (GC5), not a blocker for test-mode work | §15 |
| **O24** | **Set-off undo:** when the earning that funded a set-off is later refunded or disputed, the set-off is **reversed** — the creditor product reimburses the funding product and the seller's original debt reopens; no product ever pays another's loss | §9.12 |
| **O25** | **Escherbridge Dashboard:** only the owner, with two-factor, may create charges or refunds there; everything else goes through AZOA; Dashboard-created objects are quarantined and reconciled; restricting team access is an owner action and a launch gate | §8.4, §15 |
| **O26** | **Refund while the product's own money is pending:** the refund goes out at once, advanced from Escherbridge's earmarked share, booked as that sub-product's debt until its funds clear, capped per sub-product (`funds.refund_advance_cap_minor`); above the cap the refund waits | §9.3, §9.11 |

Decided 2026-11-29:

| # | Decision | Where it lands |
|---|---|---|
| **O27** | "i want everything to be able to leverage the escherbridge account on their behalf or use stripe keys": every tenant chooses **broker mode** (AZOA acts on its behalf on the Escherbridge account; Escherbridge MoR; node sub-balance) or **own-keys mode** (the tenant's own restricted keys and webhook secrets; tenant MoR), per environment, recorded on its credential binding row. Both modes are in this track. **Supersedes the deferral in D57 / O20** (own account as a follow-on); the rest of D57 stands — first-party products default to broker mode. Recorded as **D58** | §1, §8.0, §8.5-§8.9, §20 |
| **O28** | "escherbridge is the org owning the azoa node ... all the platforms that integrate are to be treated as azoa partners": **Escherbridge** is the organisation that owns this AZOA node and its Stripe platform account. Every integrating platform (Aevani, Glitxz, later others) is an **AZOA partner**. *Partner* is the owner-facing name for the existing **sub-product** (`CommerceSubProduct`, `sub_product_id`); no new concept | §1 vocabulary, §7.1 |
| **O29** | "we are setting them up as sellers ... in the case of glitxz we are helping set up many artists as sellers as we onboard": a partner's own sellers (Glitxz's artists, Aevani's vendors) are **payees**, each with its own connected account, onboarded with the partner's and Escherbridge's help; the partner itself is a seller only when it is a separate legal entity (assumption, §7.3a) | §7.3a |
| **O30** | "shopify will handle print on demand but certain products will be tied to certain work and certain artists or not it depends we can stitch that in later if needed": **print on demand leaves this track** (Shopify handles it); linking a product to a work and an artist is **deferred**. A nullable attribution seam exists now so it can be added without a migration | §9 (order line), §12.5, plan Phase 7 |

### 2a. Decided 2026-11-30 (revision 5, recorded as D59)

| # | Decision | Where it lands |
|---|---|---|
| **O31** | A **separate legal entity must bring its own keys** (own-keys mode) for now. None of the current apps — Aevani, Glitxz, ArdaNova, AZOA itself — is a separate legal entity, so **all use broker mode**. Closes plan Q1 as "no": `broker.allow_external_entities` stays `false` and is no longer an open question; reopening it is a new owner decision | §7.3a, §17, plan Q1 (closed) |
| **O32** | Aevani and Glitxz reach Stripe **only through AZOA**: no Stripe key on either product. Their direct-to-Stripe code is being removed now by separate lanes (not this track). The removed code's behaviour is the **reference** for the AZOA route: §3.4 names what must be carried over | §3.4, plan Phase 0a-i, Phase 3, Phase 8 |
| **O33** | **ArdaNova is a partner from phase one**, broker mode, alongside Aevani and Glitxz | §21, plan Phase 0a-i |
| **O34** | Own-keys partners are **billed by invoice for metered usage**; a per-payment cut (application fee) is not built. Own-keys **does not require** the partner to be a Connect platform (a single-merchant own-keys partner has payees disabled; multi-seller own-keys still needs the Connect-platform attestation, §8.6). Closes plan Q2 and Q3 | §8.6, §20, plan Phase 3b |
| **O35** | A refund in `awaiting_credentials` **resumes automatically** when valid keys are registered again on that binding (the §8.9 sentence, previously unreviewed, now decided). Key-compromise safety rule: **O35a** below | §8.9, §22 |
| **O35a** | *(proposed, awaiting owner confirmation; rev 5.1, promoted from assumption A5-2)* **Before resuming ANY `awaiting_credentials` refund, AZOA always checks Stripe for an existing refund on that payment and reconciles** (find-first by PaymentIntent and idempotency key), whatever the revocation reason. Key revocation records a reason, `rotated` or `leaked`, **defaulting to `leaked`** unless the operator states otherwise. For `leaked`, resume additionally needs the operator's acknowledgement of the reconciled list; nothing is resent blind. Plan question Q4 | §8.9, §22, plan Q4 |
| **O36** | **Stripe carries losses on connected accounts**: controller `losses.payments = stripe`, `requirement_collection = stripe`, `stripe_dashboard.type = express`. Consequence: a transfer reversal can be **refused** when the seller's connected balance is empty, so a refund after the seller was paid out can leave the platform balance covering the gap (booked as seller debt, §9.5) | §5, §7.3, §9.3, §20 |
| **O37** | Partner-brought sellers must be able to get a **payout account through AZOA**. Placement decided in §7.3b: commerce payees with their own connected accounts on the goods rail; the unit rail's per-person payout account and its F-H8 403 are untouched; the `GET` status leak is fixed in Phase 0a-i | §7.3b, plan Phase 0a-i |
| **O38** | `Fiat__BrandStampingStartedAt` was set on the live API at **2026-11-30T12:55:37Z**: brand stamping and the Stripe-managed-risk connected-account shape are on from that instant | §3, RUNBOOK §2.0 |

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
to `Providers/Stripe/**`, a pure rename for the unit rail (rev 5.1: the file move lands first with the namespace unchanged; the namespace rename to `AZOA.WebAPI.Providers.Stripe` and the `using` additions in all consumers happen once, at the Phase 0a-i join). Both rails depend on it; neither depends on the
other (§15).

### 3.3 Prerequisites

On main (#20): fake Stripe fixture, tenant-authority resolver, write-conflict retry helper, value-pattern
redaction. Pending: `feat/oidc-provider` (`IStepUpGuard`, `tenant_membership`, shared JCS/SHA3-256 test
vectors). This track adds commerce scenarios to the fixture (holds, balance transactions, source types,
foreign objects on a shared account), not the fixture.

### 3.4 Reference behaviour from the removed partner code (rev 5, O32)

Aevani's and Glitxz's direct-to-Stripe code is being removed by other lanes. Its behaviour is the reference
for the AZOA route; the last commits that contain it (in those products' repositories, **not verified from
this repository**):

| Carry over | Source (last commit containing it) | Lands in AZOA |
|---|---|---|
| **Glitxz payout state machine:** `pending|failed -> sending -> paid|failed|voided`; the row is **claimed** (`sending`) before the Stripe call; an **ambiguous** Stripe outcome (timeout, 5xx, network) is never treated as definite — it stays `sending` and is resolved by find-first, never retried blind or marked failed; a **refund hold** blocks paying an earning whose order has an open refund; **per-dispute rows** (one row per Stripe dispute, not a flag on the order) | Glitxz `1df7d4e6`: `apps/web/src/lib/payouts.ts`, `shipments.ts`, `stripe-outcome.ts` | `payout_instruction` states and find-first (§9.8; Phase 0a-i batch of one, Phase 3 at scale); refund hold = release blocked by an open refund (Phase 0a-i release worker, Phase 1 partial refunds); `commerce_dispute` one row per dispute (Phase 2) |
| **Aevani connected-account readiness:** country `US`; `transfers` capability `active`; `requirements.currently_due` empty; `requirements.disabled_reason` null | Aevani `394b8db1`: `plantapp/src/lib/server/services/connectOnboarding.ts`, `connectAccountStatus.ts` | §7.3 eligibility at batch build (Phase 0a-i), re-read before every send |

A flow test per row cites the source behaviour it reproduces (plan Phase 0a-i). Where the AZOA rule is
already stricter (identity approved, AML `NO_HIT`, cooling-off), both apply.

**Grounding re-checked at `df9a15c2` (rev 5).** Since rev 4, #28 landed: the unit rail opens connected
accounts under Stripe-managed risk (`Providers/Fiat/StripeConnectGateway.cs:149-175`, `LossesPayer = "stripe"`
at `:157`) and stamps its brand on objects created on the shared account
(`Providers/Fiat/FiatRailProvider.cs:207-213`); `Fiat__BrandStampingStartedAt` is set live at
2026-11-30T12:55:37Z (O38), so both are on from that instant.

## 4. Invariants

- **I1 Claim before send, token-bound key** `azoa-cx-<kind>-<rowId>-<creationToken>`; a refused claim is
  re-opened as a new incarnation with a new token.
- **I2 Find-first reconciliation** before any create on a stale claim; found objects are adopted.
- **I3 One reader.** Every payee balance and every **tenant sub-balance** comes from
  `ICommerceBalanceReader`, filtered by `(sub_product_id, environment, binding_id)` (rev 4 adds `binding_id`;
  §8.9).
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
  that would take A's cleared sub-balance below A's reserve refuses. *Rev 4:* stated per Stripe account. On
  the broker account it is the ledger rule above; on an own-keys account it holds by construction (one tenant
  per account, §8.6) and the ledger rule still runs, so money never moves between two Stripe accounts.
- **I16 Ownership from AZOA's own row (new).** The tenant (and the rail) of a Stripe object is the one on
  the AZOA row that created it, found by `(stripe_account_id, Stripe id)`. Metadata (`azoa_rail`,
  `azoa_tenant`) and `transfer_group` are routing hints only. An object with no AZOA row is **foreign** and
  quarantined. *Rev 4:* the key widens from Stripe id to `(stripe_account_id, Stripe id)` because own-keys
  accounts are distinct Stripe accounts; on an own-keys account the row must also name the binding that
  account is pinned to.
- **I17 Credentials from the binding row (new, rev 4).** Every Stripe call resolves its key through
  `ICommerceCredentialResolver` — either `Resolve(bindingId)`, where `bindingId` comes from the command's
  durable row (order, payment claim, refund, batch part, payee, lot, endpoint, cursor; tail rows inherit it from
  their parent, §8.0), or `ResolveNode(environment)`, the **node account context** from the broker holon's
  claim, for the listed node commands (§8.0). No code path reads a commerce Stripe key from
  ambient configuration, a request, a cache keyed by anything but the binding, or a holon. A row records the
  binding it was created under and keeps it for life (like the pinned policy version), so a mode change never
  retargets an open object (§8.9).

## 5. Payment model

*Rev 4:* this section describes **broker mode**. Own-keys mode uses the same charge shapes (SC&T, cards only,
the same Checkout and PaymentIntent parameters, the same `transfer_group` and metadata) on the **tenant's**
account, with the differences in §8.7 and §20: the tenant is MoR, its own account prefix forms the
descriptor, its payees are its own connected accounts, and the tenant's account must itself be a Connect
platform before it can have payees other than itself.

**SC&T on the Escherbridge platform account.** Escherbridge is merchant of record for every first-party
charge. Payees are connected accounts of Escherbridge created with **controller properties**
(*rev 5, O36:* `controller.losses.payments = stripe` — **Stripe** carries negative connected balances;
`requirement_collection = stripe`; `stripe_dashboard.type = express`; Stripe-hosted onboarding — the same
shape the unit rail uses since #28, `Providers/Fiat/StripeConnectGateway.cs:149-175`). ~~`losses.payments =
application` — Escherbridge bears negative connected balances, as SC&T requires~~ (rev 3/4 text, superseded).
**Consequence:** Stripe's liability covers the connected account's negative balance, not the platform's own
balance; a transfer reversal on a refund after payout can be **refused** when the seller's balance is empty,
and then the refund still leaves Escherbridge's balance, so the platform covers the gap until the seller's
debt is recovered (§9.3, §9.5). Connected-account dashboard: the **Express** dashboard, not `full`. Checked 2026-11-28 ([risk management](https://docs.stripe.com/connect/risk-management), [integration recommendations](https://docs.stripe.com/connect/integration-recommendations)): platform-borne losses are **not** compatible with the full Dashboard; connected accounts get Express or embedded/none. Shared sellers therefore see only the Express or embedded dashboard. Connect platform onboarding of the Escherbridge account (platform profile, marketplace business model) is a GC1 item.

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
and holds the sub-product holon id. Registration is an Escherbridge operator action in both credential modes;
there is no self-serve onboarding. *Rev 4:* a sub-product in own-keys mode is still a `CommerceSubProduct`
under the broker holon — the broker holon is the node's commerce root, not a statement that the money sits on
the Escherbridge account. Which account holds the money is the credential binding (§8.0), a CAS row.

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
| Credential binding | table | `commerce_credential_binding` (§8.0) | — | CAS-governed authority for mode, account pin and secret revisions; never a holon (it decides where money goes) |
| Payee | holon + tables | `CommercePayee` holon (person/entity, `connectedAccountId`) — **belongs to the broker** (O22) in broker mode; *rev 4:* in own-keys mode the payee holon hangs under the **sub-product**, because its connected account belongs to the tenant's account | broker (broker mode) / sub-product (own-keys) | per-sub-product enrolment, eligibility, holds, suspension and the lock are `commerce_payee`, `commerce_connected_account`, `payee_account_lock` rows; `PeerHolonIds` lists the sub-products it sells on (navigation only) |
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

*Rev 4, own-keys mode:* the same table and ceilings apply, but their purpose changes. A spike on an own-keys
tenant cannot spend another tenant's money (separate Stripe balance), so the reserve floor and exposure cap
there protect the tenant's own payees and AZOA's operational exposure (AZOA is the one sending transfers
from the tenant's balance), not other tenants. The operator may set a lower floor for an own-keys tenant;
`exposure_cap` and velocity limits stay required. The idle-key and revoked-key states feed the partner circuit
breaker (§8.8).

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
- **Rev 5 (O36): Stripe-managed losses.** A connected account that goes negative is Stripe's loss, not a
  `reserve_transaction` on Escherbridge. What still reaches Escherbridge's balance: a refund or dispute on a
  charge whose transfer was already paid out, when the transfer reversal is refused for an empty connected
  balance. That shortfall posts to the causing sub-product as the distinct ledger kind **`reversal_shortfall`**
  (rev 5.1, H3: not `connect_collection`, which keeps Stripe's meaning, a `connect_collection_transfer` after
  180 days negative) and becomes the seller's debt in that sub-product (§9.5). **The payee is held in the
  sub-product whose sale caused the debt.** Widening the hold to the payee's other sub-products needs operator
  review (rev 5.1, H1); the other partners' views of that payee show that a hold exists and that it originates
  elsewhere, with no detail about the other partner, its sales or the amount.
- **Loss attribution for a shared payee (H2).** The deficit is attributed to the sub-product whose transfer
  or reversal caused it; if ambiguous, split by that payee's outstanding transfers per sub-product inside the
  payout window and post `reversal_shortfall` to each. *(Rev 5.1: the rev 3/4 Stripe collection order,
  `losses.payments = application`, `reserve_transaction` then `connect_collection_transfer`, is deleted:
  superseded by O36. `connect_reserve` and `connect_collection` stay in the kind list for those Stripe
  balance transactions if one ever appears, §9.11.)*
- **Own-keys mode (rev 4).** Payees of an own-keys tenant are connected accounts of **the tenant's** Stripe
  account, not of Escherbridge. A person who sells on a broker sub-product and on an own-keys tenant has two
  connected accounts (one per platform account) and must complete Stripe onboarding on each; connected
  accounts do not move between platforms. AZOA-side identity (Identomat KYB/KYC, AML) is per subject and is
  reused, so `commerce_connected_account` uniqueness becomes `(environment, platform_account_id,
  stripe_account_id)` and `(environment, platform_account_id, subject)`. Loss attribution is simpler: the
  tenant's account is the only platform the payee has there, so a negative payee balance is the tenant's
  (`controller.losses.payments = application` on the tenant's platform; *rev 5:* AZOA opens own-keys payees
  with the same Stripe-managed shape as broker payees, assumption A5-4 §22), never Escherbridge's. Cross-product
  netting (O22) never crosses Stripe accounts (§9.12).
- **Per-product views do not leak.** A sub-product sees its own enrolment and "held: identity" or "held:
  account" only. The cause of an account-level hold, holds caused by another sub-product, and the payee
  holon's `PeerHolonIds` (which sub-products the seller sells on) are operator-only.

### 7.3a Seller model (O29)

Two kinds of seller, one mechanism (`commerce_payee` + `commerce_connected_account`, §7.3):

| Seller | Broker mode | Own-keys mode |
|---|---|---|
| **A partner's own sellers** (Glitxz artists, Aevani vendors; many per partner) | one `commerce_payee` per (binding, person, kind), kind `seller`; the connected account is under **Escherbridge's** platform and shared across partners (§7.3) | kind `seller`; the connected account is under the **partner's** platform account, separate from any account the same person has under Escherbridge |
| **The partner itself** | **not a payee** when the partner is a division of Escherbridge (O23: Aevani, Glitxz). Its share is the `platform` allocation party and the rounding residual, which stay on its sub-balance — that money is already Escherbridge's, so a transfer to a connected account would move Escherbridge's money to itself. ArdaNova (O33) is the same case. *Rev 5 (O31):* a separate entity may not use broker mode, so the `partner` payee kind is reserved and unused | **not a payee**: the partner *is* the platform account, so its share stays in its own balance |

**Assisted onboarding.** Escherbridge and the partner may create the seller's payee and connected account,
prefill what the partner already knows, and send invitations in bulk (many artists for Glitxz), but the Account
Link goes only to the seller (§7.3) and the seller completes Stripe's identity steps and Identomat KYB/KYC
themselves. Partner staff with `owner` may add payees (§10); nobody but the seller can submit the seller's
identity or bank details. *Rev 5.1 (H1):* a payee a partner creates stays **`invited`** until the seller accepts
that specific partner relationship in the seller's own first-party AZOA session (§7.3b); an `invited` payee gets
no transfer and no funds allocation.

**Assumption (stated, not an owner question).** O29 can be read as "every partner always has its own
connected account in addition to its sellers' accounts". The reading above is the one consistent with
revision 3, where the partner's share is the `platform` party on its sub-balance and partners are Escherbridge
divisions (O23). Both readings use the same tables (`commerce_payee.kind` already distinguishes kinds), so
they do not lead to different data models; the other reading only routes the `platform` party to a `partner`
payee. Reversal cost: low — add the payee kind and change allocation for that partner's new orders; no
migration.

### 7.3b Payout accounts for partner-brought sellers (rev 5, O37)

**What exists (verified at `df9a15c2`).** The unit rail has **one payout account per person per
environment**: `PayoutAccountFlow.AdmissionKeyFor(subjectUserId, environment)`
(`Services/Fiat/OffRamp/PayoutAccountService.cs:24-25`), with no tenant in the key. Cash-out picks the
destination by person only (`RequireReadyAccountAsync(request.SubjectUserId)` at
`Services/Fiat/OffRamp/OffRampService.cs:333`, `RequireReadyAccountAsync(subjectUserId)` at `:632`).
`POST /api/fiat/payouts/{userId}/account` refuses any tenant-consented caller with 403
(`Controllers/FiatPayoutController.cs:112-117`, commit `9b5875b1`, finding F-H8 in
`conductor/tracks/platform-stub-closeout_20261015/round4-assessment-adversarial.md:325-331`): a tenant must
not mint an onboarding link for a person's single global bank destination. The 403 is an SDK wire contract
(`sdk/azoa-wallet/src/money/AGENTS.md:70`, code `account_holder_required`) that ArdaNova mirrors (§21).
A lane that tried to let partners open that account was stopped as unsafe.

**Decision: partner-brought sellers are commerce payees with connected accounts on the goods rail.** Keys:
`commerce_payee` unique `(binding_id, subject, kind)` — one payee per binding, person and role;
`commerce_connected_account` unique `(environment, platform_account_id, subject)` as §7.3 (one per seller
per Stripe platform account, shared by that seller's broker payees). The unit rail's per-person payout
account, its admission key, its cash-out selection and the F-H8 403 are **untouched**. A person who cashes
out units *and* sells goods has two Express accounts under Escherbridge (one per rail).

**Seller consent (rev 5.1, H1).** Delivering the Account Link only to the seller does not by itself prove the
seller wants this partner. So:
- A payee a partner creates (invitation, bulk or assisted) is `invited`. It becomes `active` only when the seller
  accepts **that specific partner relationship** in the seller's own first-party AZOA session (OIDC sign-in);
  the acceptance row names the binding and the seller.
- **No transfer and no funds allocation to an `invited` payee.** Allocation at order time skips it (the
  order's seller line is refused or held, never silently reassigned); the batch builder never selects it.
- A partner **cannot attach a new payee to an existing connected account** (one the seller already holds under
  that platform account for another binding) without that acceptance. Without it the partner's request creates
  an `invited` payee and nothing else; the seller sees the invitation and decides.
- Required tests for slice `P0a-i-s10` (payees): (1) an `invited` payee receives no allocation and no transfer;
  (2) a partner-created payee pointing at a seller's existing connected account stays `invited` and is not
  attached until the seller accepts in a first-party session; (3) acceptance by a tenant-consented or API-key
  caller is refused.

Why this and not re-keying the unit-rail account to (member, tenant):
- **Rail separation (D43/D44/D56, §3.2 tripwire).** Goods money never reads or writes unit-rail rows; the
  commerce partition forbids `Services/Commerce/**` from referencing `Services/Fiat/**`. Paying goods earnings
  to the unit-rail account would couple the two rails' eligibility, holds and reversals.
- **F-H8 stays true.** The property "a tenant cannot reach a person's bank destination" is preserved, not
  relaxed. The commerce equivalent is enforced by the same rule in §7.3: the **Account Link goes only to the
  seller** — a partner (API key or staff) may *request* an invitation, AZOA delivers the link to the seller's
  own first-party AZOA session (OIDC sign-in), and the link is never returned in the partner's API response.
- **No wire break and no live migration.** Re-keying changes the admission key of existing live rows (and
  stamping is live, O38), changes cash-out selection, and changes the `account_holder_required` contract that
  the SDK and ArdaNova already code against.
- **It is already the O29/§7.3a model.** Payees per (binding, person, kind) with a connected account per platform
  account is what rev 4 specified; rev 5 fixes the keys and the link-delivery rule, rev 5.1 adds seller consent.
Cost accepted: double onboarding for people on both rails. Reversal cost: medium — reusing one account for
both rails later means a cross-rail eligibility seam and an F-H8 re-review, but no data migration of commerce
rows.

**Phase.** The keys and the link-delivery rule land in **Phase 0a-i** (minimal models and the Connect
onboarding command already ship there; the happy path pays a payee). Bulk invitations and partner-staff
`owner` assistance stay in **Phase 0b** (§7.3a assisted onboarding).

**Related finding, fixed in Phase 0a-i.** `GET /api/fiat/payouts/{userId}/account`
(`Controllers/FiatPayoutController.cs:85-92`) authorises the caller but then calls
`_accounts.GetStatusAsync(userId, ...)` without the tenant (`:92`), so any tenant holding the person's consent
reads the person's full payout-account status. Fix: a tenant-consented caller gets only the readiness
projection it needs to route the person to first-party setup, `{available, accountOpened, readyToReceive,
statusMessage}` where `statusMessage` is a generic partner-safe sentence (rev 5.1, C2). **Withheld from a
tenant caller:** the details-submitted flag, the outstanding-requirement count, the setup URL and its expiry.
The full status stays first-party. The response shape for tenant callers is a wire change to the SDK
(`sdk/azoa-wallet/src/money/`) and to ArdaNova's `AzoaCashOutClient` (§21), so the fix ships with an SDK note
and an ArdaNova work item. Tracked as finding **F-R5-1**; slice `P0a-i-s7`, which **must not merge until
ArdaNova AN-1 (§21) is deployed, with the deploy evidence recorded** (a gate, not a courtesy: ArdaNova maps
the withheld fields today).

### 7.4 Freezes

A tenant is **frozen** (no sends, no refunds beyond its sub-balance, Checkout still allowed only if the
operator chooses) when: its sub-balance is negative (§9.11); its exposure exceeds the tier cap; the
integrity reconciler fails for it; or the operator freezes it. A frozen tenant never draws on another
tenant's funds. The node-level circuit (§9.11) opens when Stripe's balance cannot cover the sum of tenant
sub-balances; it freezes **all** goods sends.

*Rev 4:* the node circuit covers **broker-mode** tenants only (they share the Escherbridge balance). An
own-keys tenant has its own **partner circuit** (§8.8), opened by its key, account or reconciliation failing;
it never opens the node circuit and the node circuit never stops it, because neither can spend the other's
balance. Both freeze kinds use the same frozen state of `sub_product_state`; the cause names which circuit.

### 7.5 Offboarding a tenant

Switches off -> cancel holds and unsent batches -> drain in-flight instructions by find-first -> settle the
sub-balance (refund window and dispute window run out; residual paid to the tenant's payees or retained per
the operator's agreement) -> ledger retained read-only.

*Rev 4, own-keys mode:* the same sequence, then: the residual stays in the tenant's own Stripe balance (it is
the tenant's money; AZOA moves nothing out); the binding goes `retiring` -> `revoked` after the last refund
and dispute window; ciphertext of both keys and every webhook secret is wiped; the tenant is told to delete its
restricted keys and its two webhook endpoints in its Dashboard (AZOA has no `webhook_write`, §8.6, so it
cannot delete them itself); the account pin is kept on the revoked row so the account cannot be bound to a
different tenant without operator action.

## 8. Credentials and webhooks

### 8.0 Credential resolution seam (rev 4)

One seam, two modes. `ICommerceCredentialResolver` (in `Services/Commerce/Credentials/**`) is the only code
that turns a binding into a Stripe key, webhook secret and expected account id. Every gateway call takes the
resolved `CommerceStripeContext(bindingId, mode, stripeAccountId, environment, key)` from it; nothing else
constructs one (architecture test: no reference to `Commerce:Stripe:*` configuration and no
`StripeCredentials` construction under `Services/Commerce/**` outside the resolver).

`commerce_credential_binding` (CAS row, hash-chained like policy rows, I13):

| Field | Meaning |
|---|---|
| `binding_id` | random id; recorded on every commerce money row created under it (I17) |
| `sub_product_id`, `environment` | one **active** binding per `(sub_product_id, environment)` (claim row `binding_active`) |
| `mode` | `broker` or `own_keys` |
| `stripe_account_id` | broker: the Escherbridge account id from the broker holon's claim; own-keys: pinned at registration (§8.6) |
| `state` | `pending_verification` -> `active` -> `draining` -> `retiring` -> `revoked` (§8.9) |
| `key_refs` | broker: names of node-config slots; own-keys: ids of `commerce_secret` rows (§8.5) |
| `endpoint_ids` | own-keys only: the partner's two webhook endpoint rows (§8.7) |
| `version`, `prev_hash`, `hash` | CAS and chain |

Resolution rules, identical in both modes: the resolver takes `bindingId` from the command's durable row,
never from ambient state; it refuses a binding in `revoked`; a `draining` or `retiring` binding refuses new
orders, Checkout Sessions, lots and payees (§8.9) but resolves for **tail rows**. A tail row is any row created
after cutover because of an earlier object — a refund, dispute, transfer reversal, debt or set-off-undo on an
old order or charge. A tail row **inherits `binding_id` from its parent order or charge row** when it is
created, never from the partner's active binding, and the resolver accepts a draining or retiring binding only
when the row's parent carries that same binding. A tail row whose parent cannot be found is quarantined, not
resolved. It checks the key prefix against `environment` on
every resolve (`rk_test_` / `rk_live_`; `sk_` refused); every Stripe response's account is compared with
`stripe_account_id`, failing closed; no client or key is cached across bindings. What differs by mode is only
**where the secret lives** (node config vs encrypted row) and **which breaker trips** (node vs partner).

**Node account context.** Some commands have no partner row to read a binding from. They resolve through
`ICommerceCredentialResolver.ResolveNode(environment)`, which returns the broker account's context from the
broker holon's claim row (`commerce_claim(kind=broker)`, account id) and the node-config key slots — never from
any other ambient value. Commands that resolve this way, and only these:
- the broker webhook endpoints' re-fetch before ownership is known (§8.4 step 3);
- the node reconciler's `GET /v1/events` sweep on the broker account and per connected account (§8.4 step 6);
- the 25-day stale-cursor find-first sweep on the broker account;
- `broker.withdraw` (§9.11);
- `Services/Treasury/StripeBalanceCheck` and the balance-transaction reconciliation (§9.11);
- the broker key health probe and revoked-key breaker (§8.1);
- operator replay of an event received on a broker endpoint (§8.4 step 7).
Own-keys equivalents (endpoint re-fetch, per-binding events sweep, find-first sweep, per-account check,
health probe, replay of a partner-endpoint event) resolve from the binding named by the endpoint row or the
cursor row, which is durable. Once a broker command has found the AZOA row, every later call in it resolves
from that row's binding.

The thin slice (Phase 0a-i) ships the seam, the row and the broker implementation; the own-keys
implementation plugs into the same interface in Phase 3b, so no call site changes.

### 8.1 Credentials (broker mode)

The Escherbridge account's keys stay in **node configuration** as today. Commerce uses a **separate
restricted key on the same account** (`Commerce:Stripe:{environment}:RestrictedKey`), with Checkout,
PaymentIntents, Refunds, Transfers, Transfer Reversals, Accounts/Account Links, Disputes write and Balance,
Balance Transactions, Charges, Events, Payouts, Tax read; no `webhook_write`, no Billing. The unit rail keeps
its own key. Two keys on one account keep the rails' blast radii and revocation separate and keep "commerce
cannot resolve unit-rail `FiatOptions` keys" true. Never tag either key as an agent key (agent-tagged keys
are "automatically subject to approval rules" covering payouts and refunds — verified 2026-11-29,
https://docs.stripe.com/keys#agent-keys). Idle-key limitation is checked daily by a health probe: "An API key
might have its access limited if it hasn't been used to create transfers, payouts, or update payout
destinations for over 180 days. You can't use a limited access key to create payouts and transfers"; access is
restored from the Dashboard (verified 2026-11-29, https://docs.stripe.com/keys#restore-api-key-access). Rev 4
permission names: Checkout Sessions `checkout_session_write`, PaymentIntents `payment_intent_write`, refunds
are under "Charges and Refunds" `charge_write`, `transfer_write` (create and reverse), `dispute_write`
(evidence) plus `file_write` (evidence uploads), `account_link_write`, `balance_read`,
`balance_transaction_source_read`, `event_read`, `payout_read`, `tax_calculations_and_transactions_write`
(verified 2026-11-29 as Stripe Apps permission names, https://docs.stripe.com/stripe-apps/reference/permissions;
that the Dashboard's restricted-key editor uses the same resource grouping is **unverified**). The
permission to create connected accounts: the Apps list shows only `connected_account_read`; the Dashboard
editor lets you "select the permission to allow for this key when accessing connected accounts" (verified
2026-11-29, https://docs.stripe.com/keys/restricted-api-keys), but the exact permission that allows
`POST /v1/accounts` with a restricted key is **unverified** — Phase 0a-i proves it in test mode.

Restored for the **node** key and secrets (dropped with the per-tenant ones in the first rev 3 commit):
- the key's environment prefix must match its slot (`rk_test_` in `Commerce:Stripe:test`, `rk_live_` in
  `live`), checked at boot and on every resolve; `sk_` refused;
- a **revoked-key breaker**: a 401/403 with the commerce key or a signature failure burst on an endpoint
  opens the node goods circuit (no retry storm) and alerts the operator;
- a **rotation runbook** (RUNBOOK §commerce-keys, written in Phase 0a-i): create the new restricted key in
  the Dashboard, set it beside the old as `RestrictedKeyNext`, deploy, verify, promote, revoke the old; for
  webhook secrets roll in the Dashboard (two signatures for up to 7 days) and keep current + previous in
  config during the overlap.

~~Removed for v1 (moved to the BYO track): per-tenant envelope encryption and KEK, rotation per tenant, two
restricted keys per tenant, key-prefix-per-tenant checks, the global unique `(environment,
stripe_account_id)` index, the per-tenant revoked-key circuit breaker.~~ *Rev 4:* all of these return as
own-keys mode, §8.5-§8.8. The broker binding keeps its keys in node config as above.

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
event types the unit rail handles, to cut noise. 16-endpoint cap is not a concern: three on the Escherbridge account (one unit, two commerce) of 16 (*rev 4 fix:* was "at most 4"; no fourth endpoint is specified). Phase 0a-i lists the account's existing endpoints and records the topology in RUNBOOK.

### 8.4 Routing on the commerce endpoint

1. Verify with the commerce secret only. Wrong `livemode` (live endpoints also receive test events) ->
   `ignored_wrong_mode`, 2xx, no alarm.
2. Inbox unique `(environment, stripe_account_id, stripe_event_id)` (rev 4, §8.7); duplicate = 2xx no-op.
3. **Resolve ownership by re-fetch + own row (I16):** re-fetch the object with the commerce key; find the AZOA
   row by `(stripe_account_id, Stripe id)` (I16; payment by PI/charge, refund by refund id or charge, dispute by charge, transfer by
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

### 8.5 Own-keys mode: key hierarchy (`CommerceSecretProtector`)

From revision 2 §8.1 (parked in `byo-stripe-account.md`), unchanged except where noted. Not
`WalletEncryptionKey`. Envelope encryption: each `commerce_secret` row gets a fresh 256-bit data key
(AES-GCM); the data key is wrapped by a **commerce KEK** identified by `kek_id` + version on the row.
Associated data = `sub_product_id|environment|binding_id|revision|purpose` (purposes `stripe-rk-onboarding`,
`stripe-rk-money`, `whsec-account`, `whsec-connect`), so a ciphertext moved to another row, binding or purpose
fails authentication. *Reconciled:* revision 2 bound to `tenant_id`; revision 3 renamed that column
`sub_product_id` and rev 4 adds `binding_id`, so a re-registration under a new binding can never decrypt the
old one's secrets.

KEK custody (O15, revived): a dedicated, versioned KEK in a Railway sealed variable (`Commerce__Kek__v1`,
`Commerce__Kek__Active=v1`), behind an `IKeyWrapper` seam so a cloud KMS can replace it by re-wrap only.
Stated residual risk: it does not protect against full compromise of the API process or the Railway project.
Trigger to move to a cloud KMS: the first own-keys partner past the `established` tier. Only the in-process
resolver decrypts; no reveal route, no admin route. KEK rotation: add v2, re-wrap in a worker, retire v1.
Broker mode stores no `commerce_secret` rows.

### 8.6 Own-keys mode: restricted keys and registration

**Two keys per own-keys binding** (the partner creates them in its Dashboard and pastes them; a self-created
live restricted key cannot be revealed again — verified 2026-11-29, https://docs.stripe.com/keys#reveal-an-api-key):
- **Onboarding key:** connected-account create/update and `account_link_write`; `connected_account_read`.
  (Exact create permission: unverified, as §8.1.)
- **Money key:** the broker commerce key's permission set from §8.1, minus connected-account write.
- Neither key gets `webhook_write`. *Reconciled:* revision 2 said Stripe treats `webhook_write` as
  administrative. That is **not** what the docs show: `webhook_write` is an ordinary resource permission
  that "lets you create, update, and delete webhook endpoints" and "receive notification payloads for all
  events ... even when the key lacks read access to the resource" (verified 2026-11-29,
  https://docs.stripe.com/stripe-apps/reference/permissions). It is withheld as **our least-privilege
  choice** (a leaked money key must not be able to add an endpoint that receives every event), not because
  Stripe forbids it. Hence the partner creates the endpoints (§8.7).
- No Billing write. Never tag either key as an agent key (§8.1).
- Documented minimum if a partner refuses two keys: one key with the onboarding permissions removed after
  payees are onboarded, recorded as a launch-gate exception.

**Registration** (partner `owner` step-up; binding starts `pending_verification`): refuse `sk_`; prefix must
match `environment`; call `GET /v1/account` with each key and require the same account id from both; **pin**
`stripe_account_id`; **unique `(environment, stripe_account_id)` among non-revoked own-keys bindings**, and
**refuse any own-keys binding whose account equals the broker holon's account** — so one partner account is
bound to at most one partner, while every broker binding legitimately pins the same Escherbridge account
(review fix: the earlier "across both modes" rule would have blocked a second broker partner); the operator compares the account's business profile with the partner's KYB-approved entity; a
capability probe confirms `card_payments` and `transfers` on the partner account and, if the partner has payees
other than itself, that the account can act as a Connect platform, with `losses.payments = application` on the
partner's platform so negative payee balances are the partner's (how to detect platform enablement from the
API: **unverified**; until proven, operator attestation recorded as gate evidence). Only then `active`.

**Rotation:** register key revision N+1 -> verify -> **refuse unless its account equals the pin** -> N
`retiring` -> after the window `revoked`, ciphertext wiped. In-flight claims are unaffected (objects belong to
the account, not the key). Stripe's own Dashboard rotation keeps old and new working "for up to 7 days"
(verified 2026-11-29, https://docs.stripe.com/keys#rolling-keys); AZOA's window must be shorter than whatever
expiry the partner chose, so registration of N+1 asks for it.

**Idle key:** the same 180-day limitation (§8.1, verified) applies to partner keys; the daily health check
(`GET /v1/balance` plus a capability probe) opens the partner circuit (§8.8) on failure and tells the partner to
restore access in its Dashboard. *Reconciled:* revision 2 said the check opens the circuit on the idle limit;
since the limit blocks only transfers/payouts, the circuit opened for that cause blocks **sends** only, and
checkout and refunds continue.

**Leak sentinel:** the rev 3 sentinel (§8.2) is extended to an own-keys run: `rk_test_SENTINEL…` registered,
a Surreal failure injected during registration and a Stripe 401, then every sink grepped; zero hits.

**Third-party operation (GC0, restored as a per-partner gate for own-keys live).** Confirm with Stripe support
and counsel that AZOA (a third party) may operate a partner's account, including Connect transfers, with
partner-created restricted keys. Docs show restricted keys are the recommended way to give a third party access
("Third-party sharing ... Safer: you hand out only the access the third party needs", verified 2026-11-29,
https://docs.stripe.com/keys/restricted-api-keys); whether that extends to Connect money movement under the
partner's agreement: **unverified**. Fallback if no: AZOA becomes a Stripe App installed by the partner using
restricted-key authentication, which issues a permissioned key on install
(https://docs.stripe.com/stripe-apps/api-authentication/rak, verified 2026-11-29 that this auth method
exists); credentials, ledger and webhooks are unchanged. Not a blocker for test mode.

### 8.7 Own-keys mode: webhook endpoints and routing

The partner creates **two endpoints in its Dashboard** per environment — account scope and Connect scope (the
same two-endpoint reason as §8.3) — at `POST /api/commerce/webhooks/stripe/t/{endpointId}` (`endpointId`
random, constant-time lookup), and pastes each signing secret. The `t/` segment keeps partner endpoints apart
from the broker's `{account|connect}` routes. 16-endpoint cap per account (rev 2; **unverified** in rev 4):
the partner's other endpoints count, AZOA uses two. Secret rotation: Dashboard "roll" with two signatures for up
to 7 days (rev 2 claim, **unverified** in rev 4); the endpoint row holds current + previous secret with
expiry.

Routing (differences from §8.4 in bold):
1. Unknown or disabled `endpointId` -> 404. Known, secret unconfigured -> 500.
2. **Verify with that endpoint's secret only.** Wrong `livemode` -> `ignored_wrong_mode`, 2xx.
3. **Attribution:** the endpoint row names the binding, so the partner is known before the body is read; the
   event's account (`event.account` for Connect, otherwise the endpoint's account) must equal the binding's
   pin, and for Connect events `event.account` must be a payee connected account of the same binding; else
   `rejected_cross_tenant`, 2xx, alert.
4. Inbox unique `(environment, stripe_account_id, stripe_event_id)` in both modes — *reconciled:* event ids
   are unique per Stripe account, not globally, and two bindings on one account (old and new after a
   switch) must dedupe the same way, so the key is the account, not the binding. Rate limit partitioned by `endpointId`.
5. Re-fetch with the binding's money key; then **I16 as in broker mode** — find the AZOA row by
   `(stripe_account_id, Stripe id)`. No row -> `quarantined_foreign`. A partner's own non-AZOA use of its
   account (its other products, Dashboard charges) is expected and counted, not alarmed, unless the hints say
   `azoa_rail=goods`.
6. Ordering, reconciler (`GET /v1/events` per binding cursor plus per connected account with
   `Stripe-Account`; 25-day stale-cursor sweep) and operator replay as §8.4.
7. **No unit-rail coexistence rule**: the unit rail never runs on a partner account, so
   `IStripeObjectOwnership` is not consulted and `FiatReversalEventHandler` is untouched by own-keys traffic.

Broker-mode attribution is by own row only (one account, two endpoints, §8.4). Own-keys attribution is by
endpoint first, then own row; both end at the same row lookup.

### 8.8 Own-keys mode: partner circuit breaker

From revision 2 §7.4. `sub_product_state.circuit` (`closed|open|half_open`, reason, since) for own-keys
bindings. Opens on: Stripe 401/403 with the money key; the partner account restricted (`account.updated`
with requirements past due or charges disabled); the idle-key limitation (sends only, §8.6); a signature
failure burst on either endpoint; the per-account reconciliation failing (§9.11). While open, workers skip
the binding (no retry storm), webhooks are stored but not dispatched (2xx), and the partner `owner` and node
operator are alerted. *Reconciled:* revision 2's `account.application.deauthorized` trigger applied to an
OAuth / App connection; with pasted keys there is no application to deauthorise, so it applies only under
the Stripe App fallback (§8.6). The payee-level equivalent (restricted payee fails its instruction, amount
returns to payable, payee on hold) is identical in both modes.

### 8.9 Mode choice and switching

The mode is chosen per `(sub_product, environment)` at registration; test and live may differ (e.g. own-keys
in test against a partner sandbox before its live keys exist). First-party products default to broker.

**Switching is "no switch with open money; drain first", with a pinned tail.** A switch is a new binding,
never an edit of the old one:
1. The partner `owner` requests it (step-up); the operator countersigns. The new binding is registered and
   verified (`pending_verification`) while the old one stays `active`.
2. **Cutover precondition (drain), checked by CAS on the old binding:** no open order or Checkout Session, no
   uncaptured auction hold, no open lot, no unsent or unapproved batch part, no `awaiting_funds` refund, no
   outstanding `refund_advance`, **zero payable** for every payee (paid out, or moved to debt), and the partner
   sub-balance on the old binding settled to its reserve. If any fails, the switch refuses with the list.
3. At cutover the old binding goes `draining` (new orders refused on it) and the new one `active`, in one
   CAS pair. New orders are created under the new binding.
4. **The tail stays on the old account.** Refunds and disputes on old orders can only happen on the account
   that took the charge, so they resolve through the old binding (I17), post to the old binding's
   sub-balance, and any resulting seller debt is recovered only from that seller's earnings on the **same**
   binding; it does not follow them to the new account. After the last charge's dispute window (120 days
   from the last capture) and a zero sub-balance, the old binding goes `retiring` -> `revoked`.
   - **Keys must outlive the tail (own-keys -> broker).** Refunds, dispute evidence and reversals on old
     orders need the old money key until the binding is `revoked`. The partner agreement carries a term that
     the partner keeps both keys and both endpoints valid until AZOA marks the binding `revoked`, and a launch
     gate item (GC1') records the partner's acceptance. The first 401/403 on a `draining` or `retiring`
     binding alerts the partner `owner` and the node operator at once. If the partner revokes anyway, AZOA can
     no longer refund or submit evidence for old orders: those refunds stop at `refund.status = awaiting_credentials` (a waiting state like `awaiting_funds`: the
     refund is recorded, nothing is sent, and it resumes if valid keys are registered again on that binding — *decided, O35 (rev 5); safety rule for a compromised key: O35a, §2 and plan Q4, awaiting owner confirmation*), open
     disputes go unanswered and are likely lost, and the resulting loss and seller-debt bookings are the
     partner's (it holds the money and the account). AZOA does not fund them from the broker account.
   - **Tail seller debt is effectively unrecoverable in-ledger.** A draining binding takes no new orders, so a
     seller's debt arising in the tail can only be set against that seller's remaining unpaid earnings on the
     old binding, which the drain has already brought to zero. **Default: it is a cost of switching borne by
     the partner** — it runs the normal write-off path (§9.5) on the old binding after N days and the partner
     absorbs it. Not adopted: recovering it in the ledger from the seller's earnings on the new binding, which
     would book a debt on one account against payouts made from another account (I15, I17).
5. **Payees re-onboard** on the new platform account (connected accounts do not transfer between platforms,
   §13). Their AZOA identity is reused; Stripe onboarding is repeated. A payee is not eligible on the new
   binding until its new connected account passes §7.3.
6. Money never moves between the two Stripe accounts. Any residual on the old broker sub-balance is paid to
   its payees or retained per the operator agreement (§7.5); any residual on an old own-keys account is the
   partner's.

Why not a cheaper live switch: moving open payables would mean a transfer between two platform accounts,
which SC&T does not do, and splitting one order across two bindings breaks I17. Draining is bounded by the
hold period (14 days after delivery) plus fulfilment, which the partner can plan around.

## 9. Data model

All money rows (rev 4: column names follow §7.1, `sub_product_id`): `sub_product_id`, `environment`, `*_minor` with `ASSERT >= 0` and upper bounds, `currency =
'USD'`, checked arithmetic.

| Table | Key fields | Uniqueness / guarantee |
|---|---|---|
| `commerce_tenant` | sub_product_id, capabilities, descriptor_suffix, active_policy_version, frozen, switches | unique sub_product_id; unique descriptor_suffix |
| `commerce_tenant_trust` | sub_product_id, tier, ceilings, reserve_floor_minor, exposure_cap | unique sub_product_id |
| `commerce_tenant_role` | sub_product_id, user_id, role (`support`) | `owner`/`finance_approver` live in `tenant_membership` |
| `commerce_policy` | sub_product_id, version, json, hash, prev_hash | unique (sub_product_id, version) |
| `commerce_catalog_item` | sub_product_id, environment, product_ref, payee_id, unit_minor, tax_code, item_class (*rev 5.1, GC5:* `goods` default, or `security_like`/`token`/`share`/`ico_like`/`crowdfunding`) | unique (sub_product_id, environment, product_ref) |
| `commerce_connected_account` | environment, stripe_account_id, subject (person/entity), identity_status, capability_status, payable_after, hold | unique (environment, platform_account_id, stripe_account_id); unique (environment, platform_account_id, subject) (rev 4, §7.3; adds `platform_account_id`) |
| `commerce_payee` | sub_product_id, environment, binding_id, subject, kind, connected_account_id, status | unique (binding_id, subject, kind) (*rev 5 (O37, §7.3b); rev 5.1, H4:* this is the only payee uniqueness rule. The older `(sub_product_id, environment, kind, connected_account_id)` rule is **removed**: it is redundant (one connected account per person per platform account, §7.3, makes it say the same as the rule above) and it would wrongly refuse an `invited` payee that has no connected account yet, and a payee of the same person under both a draining and a new binding of one sub-product) |
| `commerce_order` / `_line` | as revision 2 (request_key + hash, pinned policy, buyer-only delivered); *rev 4 (O30)*: `_line` gains nullable `work_id` and `attributed_payee_id`, frozen at order time from the catalog item, **stored but read by no allocation** | as revision 2 |
| `commerce_catalog_item` attribution (rev 4, O30) | nullable `work_id`, `attributed_payee_id` on the catalog item / `CommerceCatalogItem` holon | unset for every item until the attribution follow-on |
| `commerce_payment_claim`, `commerce_payment` | as revision 2 plus `balance_transaction_id`, `available_on`, `fee_minor` | unique (environment, stripe_payment_intent_id) |
| `commerce_allocation` | party (`payee|platform|affiliate|tax|processor_fee|royalty`) | sum == captured |
| `commerce_earning`, `commerce_ledger_event` | as revision 2 (earning- and payee-scope uniqueness, hash chain) | |
| `affiliate_commission`, `affiliate_attribution` | as revision 2 | |
| `commerce_refund`, `_allocation`, `commerce_dispute` | as revision 2 | |
| `debt_reservation` | as revision 2 | |
| `tenant_funds_event` | sub_product_id, environment, source_type, kind (full list: §9.11), amount_minor (signed), stripe_ref, prev_hash, hash | unique (sub_product_id, environment, kind, stripe_ref); hash chain per tenant |
| `tenant_funds` | sub_product_id, environment, version | the I10 last lock; sends and refunds CAS here |
| `payout_batch`, `payout_batch_part`, `payout_instruction` | as revision 2 (≤ 50 lines / 64 KiB per approved part) | |
| ~~`node_send_slot`~~ | — | replaced by `account_send_slot` below (rev 4) |
| `stripe_foreign_object` | environment, object_type, stripe_id, hints, first_seen, count | quarantine (§8.4) |
| `auction_lot`, `open_lot`, `auction_bid`, `auction_hold` | as revision 2 | |
| `commerce_webhook_event` | environment, stripe_account_id, binding_id, stripe_event_id, status | unique (environment, stripe_account_id, stripe_event_id) (rev 4: was (environment, stripe_event_id)) |
| `commerce_credential_binding` (rev 4) | §8.0 | one active per (sub_product_id, environment); unique (environment, stripe_account_id) among non-revoked **own-keys** bindings; an own-keys binding may not pin the broker account; broker bindings all pin the broker account |
| `commerce_secret` (rev 4, own-keys) | binding_id, purpose, revision, kek_id, kek_version, wrapped_dek, ciphertext, nonce, state | unique (binding_id, purpose, revision) |
| `commerce_webhook_endpoint` (rev 4, own-keys) | endpoint_id, binding_id, scope (`account|connect`), secret refs (current, previous, expiry), enabled | unique endpoint_id; unique (binding_id, scope) |
| `account_send_slot` (rev 4) | environment, stripe_account_id, holder, reserved_minor, version | generalises `node_send_slot`: one per Stripe account; the broker account's row is the node slot |

*Rev 4:* every money row in this table also carries `binding_id` (I17), and every key that included a Stripe
object id now also includes `stripe_account_id` (I16).

Removed versus revision 2: `commerce_stripe_credential` (rev 4: replaced by `commerce_credential_binding` +
`commerce_secret`), ~~`commerce_webhook_endpoint`~~ (restored for own-keys), `commerce_tenant_gate.GC0`
(rev 4: GC0 is a `sub_product_gate` row for own-keys live), per-tenant `tenant_send_slot` (replaced by
`tenant_funds` + `account_send_slot`).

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
  *Rev 4, own-keys:* the refund advance (O26) **does not exist** — Escherbridge's earmarked share is on a
  different Stripe account and cannot fund it. A refund short of the tenant's available sub-balance waits
  (`awaiting_funds`) until funds clear; above total it needs the tenant's `finance_approver`, not the node
  operator, since the shortfall would hit the tenant's own account. Stripe `pending` refunds on an own-keys
  account open that tenant's circuit only.
- **9.4 Disputes** — sellers own the dispute: notified at once, evidence through the tenant by the policy
  deadline, earnings reversed while open; Escherbridge (as account holder) submits the evidence. Fees on the
  tenant's loss account while open; on **lost for any reason** both fees become the seller(s)' debt by share;
  on won the tenant keeps the received fee and Stripe returns the countered fee. Funds movements also post
  `dispute_withdrawn` / `dispute_reinstated` / `fee` to the tenant's sub-balance. *Rev 4, own-keys:* the
  allocation rules are identical (they are tenant policy), but the **tenant** is the account holder that
  submits evidence (AZOA does it with the tenant's money key) and bears the loss Stripe debits; Escherbridge
  carries no liability for an own-keys tenant's disputes or its payees' negative balances.
- **9.5 Unrecoverable debt** — unchanged (tenant absorbs after 180 days; seller suspended in that tenant).
- **9.6 Fulfilment** — unchanged.
- **9.7 Debt reservation protocol** — unchanged; reversal proceeds post `reversal_in` to the tenant that
  made the transfer.
- **9.8 Payout batches** — unchanged approval contract (JCS/SHA3-256, parts ≤ 50 lines / 64 KiB, each part
  held until its own approval, send re-derives the digest). Send changes: (a) claim the `account_send_slot` of the binding's account (rev 4; for the broker account this is the former `node_send_slot`); (b)
  CAS `tenant_funds`; (c) **tenant check**: tenant cleared sub-balance (card source, `available`) −
  part total ≥ tenant reserve; (d) **node check — the one formula used everywhere** (send, refund advance, `broker.withdraw`):
  `available.card − connect_reserved − amount ≥ node_reserve + Σ all goods sub-balances (the sender's at its
  post-send value) + unit-rail published liability + Escherbridge earmarked share`. The unit-rail liability
  comes from `IUnitRailPublishedLiability` (neutral interface in `Providers/Stripe/**`, implemented by the
  unit rail in Phase 3). **Until it exists (Phases 0a-2), sends refuse unless
  `Commerce:UnitLiabilityCeilingMinor` is set** to a conservative operator-chosen ceiling, which stands in
  for the term; (e) per instruction as revision 2; post `transfer_out` in the same transaction as
  `transferred`.
  *Rev 4:* step (a) claims the `account_send_slot` of the binding's account. Step (d) is evaluated **per
  Stripe account**. On the broker account it is the formula above. On an own-keys account it is
  `available.card − connect_reserved − amount ≥ tenant reserve + this tenant's goods sub-balance (post-send)`
  — no unit-rail term (the unit rail never uses that account) and no Escherbridge earmarked share (none is
  held there). The tenant's other, non-AZOA money on its own account is not AZOA's to protect and is not in
  the formula; it shows up as foreign balance transactions (§9.11).
- **9.9 Timers** and **9.10 integrity reconciler** — unchanged, plus §9.11.

### 9.11 Tenant sub-balances and node reconciliation (new)

Stripe holds **one** balance for Escherbridge. AZOA keeps a ledger-enforced sub-balance per `(tenant,
environment, source_type)` from `tenant_funds_event`:
Full kind list (amounts in minor units, signed; each names its Stripe balance transaction or AZOA row):
- **In:** `charge_pending` at `paid` (gross), `charge_available` (pending -> available at `available_on`),
  `dispute_reinstated`, `dispute_fee_returned` (countered fee on a win), `reversal_in`, `refund_failed_return`
  (a failed refund's money comes back), `setoff_credit`, `setoff_reversal_credit`. (*Rev 4 fix:*
  `refund_advance_repaid` was also listed here with the note "out of this sub-product: see Out"; it moves money
  from the sub-product back to Escherbridge's earmarked share, so it is an **Out** kind only.)
- **Out:** `processor_fee` (from the balance transaction), `refund`, `refund_advance` (in as a liability:
  the refund leaves; the advance is debt), `dispute_withdrawn`, `dispute_fee`, `transfer_out`, `setoff_debit`,
  `setoff_reversal_debit`, `connect_reserve` (Stripe's `reserve_transaction` on the platform balance while a payee account is negative),
  `connect_collection` (`connect_collection_transfer` after 180 days negative; [account balances](https://docs.stripe.com/connect/account-balances)),
  `reversal_shortfall` (*rev 5.1, H3:* a transfer reversal Stripe refused because the seller's connected balance was empty; the refund is paid from the platform balance and the gap becomes the seller's debt in the causing sub-product, §7.3, §9.5; an AZOA posting, not a Stripe balance transaction of its own),
  `tax_liability` (tax collected moves to Escherbridge's tax liability), `refund_advance_repaid`.
- **Reserve:** `reserve_hold` / `reserve_release`.
- **Rounding:** `rounding_residue` (the largest-remainder residual that the platform party keeps).
- **Operator:** `operator_adjust` (named reason, operator step-up).
- **Cleared** = available − reserve − outstanding `refund_advance`. Only cleared funds are spendable.

**Node reconciliation (daily, and incrementally before every send part).** `GET /v1/balance` has no
per-product breakdown, so the equality is proven from **balance transactions**: every balance transaction
(`GET /v1/balance_transactions` by `available_on`, card source) must map to **exactly one owner** — a goods
sub-product (via the AZOA row for its source object), the unit rail (via `IStripeObjectOwnership` = not goods
and a unit row), or Escherbridge's own share (fees, withdrawals, operator adjustments). `reserve_transaction` (-> `connect_reserve`) and
`connect_collection_transfer` (-> `connect_collection`) map to the sub-product by the §7.3 attribution rule; the
refund's own balance transaction maps through its refund row, and `reversal_shortfall` is the matching AZOA posting. An **unmapped**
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

**Own-keys mode (rev 4).** Who holds the funds: the tenant's Stripe account, so the money is the tenant's,
not Escherbridge's, and there is no commingling with other tenants. The sub-balance ledger **still applies**
(same `tenant_funds_event` kinds, same I3 reader, same "cleared" definition), keyed by `binding_id`, because
AZOA still needs to know how much of that balance is owed to payees, reserved, or the tenant's own. What
changes:
- Kinds that cannot occur: `refund_advance`, `refund_advance_repaid` (§9.3), `setoff_*` (§9.12), and
  Escherbridge's `tax_liability` (tax is the tenant's, posted to the tenant's own tax liability kind
  `tax_liability_tenant`).
- **Per-account reconciliation** replaces the node formula for that account. Every balance transaction on the
  tenant account is mapped to an AZOA row of that binding or classified **foreign** (the tenant's own other
  business). Foreign transactions are expected and **not** a mismatch. So the check is one-sided, not an
  equality: AZOA requires `Stripe available.card − connect_reserved ≥ partner goods sub-balance + partner
  reserve` before every send part, and daily that every AZOA-mapped transaction agrees with its ledger event.
  A shortfall opens the **partner circuit**, never the node circuit.
- **What this check cannot see, stated plainly.** In own-keys mode the sub-balance is **a claim AZOA asserts
  about the partner's balance, not a guarantee**. `available.card` includes the partner's unrelated card
  revenue, so a partner that pays out money owed to payees is masked as long as its other revenue covers the
  difference; the check fires only when the whole balance is short. The partner can also refund AZOA charges
  or change settings from its own Dashboard. What AZOA does: Dashboard refunds on AZOA charges resolve through
  the charge's row (as §8.4) and post to the sub-balance; the daily health check **re-reads the payout
  schedule** and opens the partner circuit for sends if it is no longer manual; the partner agreement makes
  the partner liable to its payees for amounts the ledger shows as owed. Flow test: with foreign revenue on
  the account, a payout of money owed to payees is **not** detected by the balance check (documented
  limitation) but a payout-schedule change is, and a Dashboard refund on an AZOA charge posts to the
  sub-balance.
- Payouts on the tenant account are the tenant's setting. AZOA cannot impose O21 (manual payouts) on an
  account it does not own; registration **records** the payout schedule and the binding refuses `active` in
  live unless it is manual, because automatic payouts "can interfere with transfers that don't have a
  defined source_transaction" (rev 3 citation, §9.11 above). This is a launch gate for the tenant, not a
  Stripe-enforced rule.
- Negative sub-balance: the tenant's own account goes negative, per its own Stripe settings; AZOA books it as
  the tenant's own loss, not as debt to Escherbridge.
- The node treasury check (`Services/Treasury/StripeBalanceCheck`) **excludes own-keys accounts**; its formula
  and its circuit are about the Escherbridge account only.

### 9.12 Cross-product set-off (O22)

*Rev 4:* set-off runs only **between broker-mode sub-products**. An own-keys tenant never participates, as
creditor or debtor: set-off would move value between two Stripe accounts (the seller's two connected accounts
sit on different platforms), and the ledger rule "only that seller's own earnings move" cannot be honoured
without a cross-account transfer. A seller with debt on an own-keys tenant is recovered on that tenant only.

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
  *Rev 4:* restored for own-keys bindings — registering, rotating or revoking keys, adding or rolling endpoint
  secrets, and requesting a mode switch need the tenant's `owner` step-up; a switch also needs the operator's
  countersign (§8.9). Broker-mode credentials stay node config.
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

~~POD (artist + platform, O13) and Glitxz-only royalties as revision 2.~~ *Rev 4 (O30):*

### 12.5 Print on demand and attribution

- **Print on demand is out of this track.** Shopify handles POD; this track does not design the Shopify
  integration, take POD payments, or compute a POD split. Removed: revision 2 §12.5's "POD orders take the
  goods path with an artist + platform split". O13 (no owner share) still holds wherever POD lives.
- **Product-to-work-to-artist attribution is deferred.** Some products will be tied to a work and an artist,
  some not. Trigger to revisit: **the first product whose revenue must be attributed to an artist** (follow-on
  `commerce-work-attribution`).
- **Seam that exists now, so attribution needs no migration:** nullable `work_id` and `attributed_payee_id`
  on catalog items and order lines (§9), frozen into the line at order time like the price; the `royalty`
  allocation party already exists in the enum. Nothing reads them today (architecture test: no allocation
  code references them). The follow-on adds the allocation rule and a policy field; old lines with nulls stay
  unattributed.
- **Kept:** Glitxz-only resale royalties on auction lots. They do not depend on POD: a lot already references
  its `CommerceWork` (§7.1), and the artist is that work's payee.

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
  *Rev 5.1 (M4), securities-like sales:* **no securities-like, token, share, ICO-like or crowdfunding sale is
  charged through broker mode (the shared Escherbridge Stripe account) without counsel approval recorded**
  (a `sub_product_gate` row for GC5 naming the item class). Until it exists, such flows are **refused at the
  commerce API for broker bindings**: an order line whose catalog `item_class` is not `goods` is refused with
  `counsel_approval_required`, never sent to Stripe. Every phase in which a sale can be charged carries this
  as an exit criterion (plan, every phase from 0a-i); ArdaNova surfaces it covers: §21.

~~The GC0 "third party operating a tenant's account" gate is removed for v1 (AZOA operates its own operator's
account); it moves to the BYO track.~~ *Rev 4:* GC0 is restored **for own-keys bindings in live** (§8.6), per
tenant. *Confirmed 2026-12-31 (broker model):* Escherbridge, LLC operates its own Stripe platform account
directly as broker/MoR for all current first-party partners (Aevani, Glitxz, ArdaNova, AZOA), so broker mode
is cleared on GC0; the third-party-operation GC0 check remains required only before an external partner's
own-keys live binding activates (Phase 3b). Own-keys live also needs, per tenant: GC1' — binding `active` (both keys verified, account pinned,
business profile matched to KYB entity, Connect platform attested if it has payees), both tenant endpoints
verified with a signed test event, payout schedule recorded as manual; GC2-GC4 as above against the tenant's
account; GC5' — the tenant's own regulatory position (§17) recorded. The node gates GC1/GC2 (Escherbridge
account) are not needed for a node whose only tenants are own-keys, but every current node has broker
tenants, so they stay.

*Rev 4, two rails:* the unit rail runs only on the Escherbridge account; own-keys accounts carry goods only, so
§15's separation rules (keys, endpoints, `IStripeObjectOwnership`, treasury check) are about the broker account
and do not extend to tenant accounts.

## 16. Tax

Checked 2026-11-28 ([tax for marketplaces](https://docs.stripe.com/tax/tax-for-marketplaces), [tax for platforms](https://docs.stripe.com/tax/tax-for-platforms)): a marketplace follows the standard guide on its own account and "withhold[s] the collected tax amount from payouts to connected accounts"; transfers exclude the Session's tax total. Stripe Tax calculates and collects only where the business is registered; registration and filing are Escherbridge's. The Checkout `automatic_tax.liability` value for this case: **unverified**. PaymentIntents need the Tax Calculation API, with tax transactions and refunds accounted by AZOA; dispute handling: **unverified**
Stripe Tax on the Escherbridge account: `automatic_tax` on Checkout; Tax Calculation API at capture for
auctions. **Registrations, nexus and marketplace-facilitator obligations are Escherbridge's, across all
first-party products combined** (nexus thresholds aggregate across products). Stripe does not adjust tax to
the captured amount or reverse tax on disputes; those are Escherbridge's duties. Product tax codes per
catalog item. Tax never enters a payee or tenant sub-balance; it is posted to an Escherbridge tax liability.

*Rev 4, own-keys:* the same mechanics (`automatic_tax`, Tax Calculation API, marketplace withholding from
transfers) run on the **tenant's** account against the **tenant's** Stripe Tax registrations; nexus,
registration, filing and facilitator obligations are the tenant's, and the tenant's volume does not count
toward Escherbridge's nexus. Tax is posted to the tenant's tax liability. Registration records whether Stripe
Tax is active on the tenant account; if not, `automatic_tax` is off and the tenant attests it handles tax
(gate evidence).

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
- **Securities:** POD owner share and group ownership remain counsel-gated follow-ons. *Rev 5.1 (GC5):* any
  securities-like, token, share, ICO-like or crowdfunding sale through the shared broker account needs counsel
  approval first (§15); ArdaNova's token surfaces are named in §21.
- **1099-K / 1099-NEC:** Escherbridge files for all connected accounts via Stripe Connect.

Flags that change in **own-keys mode** (rev 4; flags, not advice):
- **MoR and customer contract:** the tenant is merchant and seller of record; the buyer contracts with the
  tenant, not Escherbridge. Escherbridge's broker/payment-facilitator-like flag does not apply to that tenant.
- **Third-party operation:** AZOA (operated by Escherbridge) moves money on another business's Stripe account
  with its keys — GC0 (§8.6). Counsel on whether this makes Escherbridge the tenant's agent or service
  provider, and what the service agreement must say about liability for AZOA errors (a wrong transfer is now
  paid from someone else's balance).
- **Money transmission:** funds are received by the tenant and paid to the tenant's sellers on the tenant's
  platform; any marketplace exemption analysis is the tenant's. Escherbridge holds no tenant funds.
- **Commingling:** none across tenants; a tenant's AZOA money and its other business share its own balance.
- **Tax and 1099:** the tenant's registrations and the tenant's 1099 filing for its connected accounts.
- **Key custody:** AZOA holds encrypted credentials for another business's account — a security commitment
  that belongs in the tenant agreement (KEK residual risk, §8.5).
- *Rev 5 (O31): closed — a separate legal entity must use own-keys; the flag below is why.*
  **Broker mode for a separate legal entity** (former plan Q1) would make Escherbridge MoR
  for another company's sales: Escherbridge carries that company's chargeback liability, its sales count
  toward Escherbridge's aggregated tax nexus, Escherbridge's 1099 duties extend to that company's sellers, and
  the payment-facilitator-like flag sharpens because Escherbridge is no longer selling its own divisions'
  goods. The spec refuses it (node switch `broker.allow_external_entities = false`, now fixed by O31).
  Flags, not advice.

## 18. Out of scope and follow-on tracks

Out of scope: custody, non-USD, ownership trading, tax computation, clawback invoices, embedded Checkout,
buyer KYC, extended/incremental authorisation and overcapture.

| Track | Contents | Trigger |
|---|---|---|
| ~~`commerce-byo-stripe-account`~~ | **Withdrawn by O27 (rev 4)**: its contents are own-keys mode in this track (§8.5-§8.9, plan Phase 3b) | — |
| `commerce-work-attribution` (O30) | product -> work -> artist attribution and its allocation rule, using the §12.5 seam | first product whose revenue must be attributed to an artist |
| `commerce-stripe-app-auth` | Stripe App with restricted-key authentication as the own-keys credential source (§8.6 fallback) | GC0 answer is no, or a tenant refuses to paste keys |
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
(§9.11). *Rev 4:* those findings are live again for own-keys mode and are answered in §8.5-§8.9 (B1 KEK §8.5;
B4 two keys, B5/B6 rotation and revocation §8.6; A1 global account uniqueness §8.6; A3/A4 per-tenant endpoints
§8.7; Stripe #2 `webhook_write` corrected in §8.6; GC0 §8.6, §15).

## 20. By-mode matrix (rev 4)

Rev-4 sections (§8.0, §8.5-§8.9, this section) say "partner"; older sections say "tenant" or "sub-product" for the same thing (§1 vocabulary).

"Same" means the text in the cited section binds both modes unchanged.

| Area | Broker mode | Own-keys mode | Identical in both |
|---|---|---|---|
| Credentials (§8.0) | node config slots, one commerce key on the Escherbridge account | two partner keys per binding, envelope-encrypted (§8.5-§8.6) | resolver seam, binding row, prefix check, account pin check on every response, I17 |
| Merchant of record, descriptor (§5) | Escherbridge; `ESCHERBRID* <suffix>`, suffix ≤ 10 | partner; the partner account's own prefix, optional suffix validated against that prefix's length (reading the prefix from the account object: **unverified**) | per-product AZOA receipt; checkout terms name the MoR |
| Who holds funds (§9.11) | Escherbridge's one balance; partner sub-balance on the node ledger | the partner's own balance; sub-balance still kept per binding | `tenant_funds_event`, I3 reader, cleared definition |
| Send check (§9.8) | node formula incl. unit-rail liability and Escherbridge share | per-account formula, partner terms only | claim slot, CAS `tenant_funds`, find-first |
| Reconciliation (§9.11) | every balance transaction maps to one owner; equality; node circuit | AZOA transactions must match; foreign expected; one-sided check; partner circuit | daily + before each part |
| Refund advance (O26) | yes, capped | none; refund waits | refund against available |
| Cross-product set-off (O22) | between broker sub-products, behind switch | never | — |
| Payees / sellers (§7.3, §7.3a) | one connected account per seller under Escherbridge, shared across partners; a division partner is not a payee | connected accounts of the partner's account, per partner; the partner is the platform, not a payee | AZOA identity/AML per subject, eligibility rules, assisted onboarding, Account Links only to the seller |
| Webhooks (§8.3/§8.7) | owner creates two commerce endpoints on the one account (beside the unit endpoint); attribution by own row | partner creates two endpoints per binding; attribution by endpoint -> binding, then own row | no `webhook_write` on any commerce key; verify, wrong-mode ignore, inbox, re-fetch, I9, I16, reconciler, replay |
| Object ownership (I16) | metadata stamping as hints + own row; unit-rail coexistence via `IStripeObjectOwnership` | account pin + own row; no unit rail | own row is the authority |
| Trust tier, freezes (§7.2, §7.4) | protect other partners on one balance; node circuit | protect the partner's payees and AZOA exposure; partner circuit | same table and frozen state |
| Disputes, losses (§9.4) | Escherbridge account holder; Stripe carries negative connected balances (O36), Escherbridge covers refused reversals | partner | seller-owns-dispute allocation, fee kinds |
| Paying Escherbridge (O34) | `platform` allocation on the sub-balance | invoice for metered usage, outside the ledger; no application fee | — |
| Who may use it (O31) | partners that are not separate legal entities (all current: Aevani, Glitxz, ArdaNova, AZOA) | required for a separate legal entity; Connect platform needed only for multi-seller | — |
| Tax (§16) | Escherbridge registrations, aggregated nexus | partner registrations | mechanics |
| Payout schedule | manual on Escherbridge (O21) | partner's setting; live requires manual (gate) | sends refuse when balance short |
| Switching (§8.9) | — | — | no switch with open money; drain first; tail pinned to old binding; payees re-onboard |
| Offboarding (§7.5) | residual per operator agreement | residual stays with the partner; keys and endpoints removed by partner | sequence |
| Launch gates (§15) | GC1-GC5 | GC0, GC1', GC2-GC4, GC5' per partner | per-phase security review |
| Regulatory (§17) | broker/MoR, commingling, money transmission flags on Escherbridge | third-party operation, key custody; MoR/tax/1099 on partner | flags, not advice |

**Stripe facts this revision relies on that are unverified** (each also marked in place): the permission
that lets a restricted key create connected accounts (§8.1); whether the Dashboard key editor groups
permissions as the Apps reference does (§8.1); how to detect from the API that a partner account is enabled
as a Connect platform — required before an own-keys partner has payees of its own, with
`losses.payments = application` putting payee losses on the partner; until proven this rests on operator
attestation (§8.6); reading the descriptor prefix from the account object (§20); third-party operation of
Connect money with partner keys (GC0, §8.6); the 16-endpoint cap and two-signature secret roll (§8.7).

**Invariants changed by rev 4 and why:** I3 and I16 widen their keys (`binding_id`, `stripe_account_id`)
because there is more than one Stripe account; I15 is restated per account because own-keys accounts are not
commingled; I17 is new (the seam). The rev 3 claim "commerce has no per-partner secrets" (O15 moot, §8.1) is
withdrawn. The rev 2 claim that Stripe treats `webhook_write` as administrative is corrected (§8.6). No other
invariant changes.

**Rev 3 text found contradictory while revising (all fixed in the text by the rev 4 review pass):** §8.3 says "at most 4 of 16" endpoints and plan Phase 9
documents "four endpoints", but rev 3 specifies three on the Escherbridge account (one unit, two commerce);
the fourth is never named. Phase 0a-i records the real count. §9 still names the column `tenant_id` while
§7.1 says every money row's column is `sub_product_id`; rev 4 follows §7.1. The §9.3 refund text says
"booked against Escherbridge's earmarked share" and the kind list books `refund_advance_repaid` under both In
and Out; rev 4 leaves it, flagged for the Phase 3 author.

## 21. ArdaNova touchpoints (rev 5, O33)

Read from `Escherbridge/Ardanova` `origin/main` at `2e44d82` (read-only; nothing in that repository was
changed). Paths below are relative to that repository.

**What exists.** ArdaNova is a project/task marketplace that already talks to AZOA's **unit** rail through
its .NET backend (BFF calls it with tenant API keys, `Azoa__*` settings in
`ardanova-backend-api-mcp/.env.example:27-41`, including `Azoa__TenantApiKey` and
`Azoa__EnableFundingCheckout=false`). It holds **no Stripe key**; its card rail was retired
(`ardanova-client/prisma/migrations/20260909100000_retire_card_rail_and_guild_split/`).

| Touchpoint | Path | AZOA route |
|---|---|---|
| Funding checkout (unit rail) | `ardanova-backend-api-mcp/api-server/src/ArdaNova.Infrastructure/Azoa/AzoaFiatRailGateway.cs:29-53,123` | `/api/fiat/checkout/*`, `/api/fiat/price-schedule`, `/api/fiat/checkout/capabilities` |
| Cash-out and payout destination | `ardanova-backend-api-mcp/api-server/src/ArdaNova.Infrastructure/Azoa/AzoaCashOutClient.cs:30,50,73-78,97,147,167-190` | `/api/fiat/payouts/{avatarId}[/availability|/account]`; `GET` and `POST .../account` (the POST is the F-H8 403 path, §7.3b) |
| Task holds / escrow (unit holds) | `.../ArdaNova.Infrastructure/Azoa/AzoaHoldClient.cs`, `.../ArdaNova.Application/Services/Implementations/TaskCommerceService.cs`, `TaskEscrowServices.cs` | AZOA holds, custody tenant id |
| Settlement, allocation, custodial accounts | `.../Services/Interfaces/IAzoaSettlementGateway.cs`, `IFiatRailGateway.cs`, `AzoaAllocationService.cs`, `AzoaCustodialAccountService.cs`, `PayoutService.cs` | unit rail |
| Refusal-code mirror of the SDK | `ardanova-client/src/lib/azoa-money/transport.ts:71,236`, `ardanova-client/src/lib/commerce/money-refusal.ts:10`, `on-ramp-status.ts:170` | mirrors `sdk/azoa-wallet/src/money` codes incl. `account_holder_required`; does not depend on the SDK package |
| Integration contract | `conductor/ARDANOVA-AZOA-INTEGRATION-CONTRACT.md` | names `sdk/azoa-wallet/src/api/client.ts` (`:481`) |
| Game SDK | `ardanova-game-sdk/` | no AZOA fiat or payout calls found |

**What each phase changes for ArdaNova.**
- **0a-i:** a broker binding for ArdaNova (suffix `ARDANOVA`, 8 ≤ 10) registered by the minimal operator
  command beside Aevani's; no ArdaNova code change. The `GET .../account` fix (F-R5-1) changes what a
  tenant-consented caller sees — **ArdaNova's `AzoaCashOutClient.DestinationAsync`
  (`ardanova-backend-api-mcp/api-server/src/ArdaNova.Infrastructure/Azoa/AzoaCashOutClient.cs:167-190`) maps
  `DetailsSubmitted`, `OutstandingRequirementCount`, `SetupUrl` and `SetupUrlExpiresAt`, which a tenant caller will no longer receive**
  (it keeps `Available`, `AccountOpened`, `ReadyToReceive` and `StatusMessage`).
- **0a-ii:** ArdaNova's registration migrates onto the holon abstraction with the others.
- **0b:** ArdaNova staff roles (`tenant_membership`) and assisted payee invitations for its members who sell.
- **1-3:** none specific; ArdaNova inherits per-product receipts, disputes, set-off as a broker partner.
- **5:** storefront API and SDK `commerce/` — the first phase where ArdaNova can sell goods through AZOA.
- Phases 3b, 6-8: none (ArdaNova is broker; auctions, royalties and migration are Glitxz).

**ArdaNova work items the track schedules (in the ArdaNova repository, by its owners):**
1. **AN-1 (with Phase 0a-i, before F-R5-1 deploys; gates slice `P0a-i-s7`):** `AzoaCashOutClient.DestinationAsync` and its wire type
   accept the tenant readiness projection `{available, accountOpened, readyToReceive, statusMessage}`; tests in `ardanova-backend-api-mcp/api-server/tests/` cover a
   tenant-scoped `GET` response without full status.
2. **AN-2 (Phase 0b):** a "set up your payout account" hand-off that sends the member to AZOA first-party
   setup (the 403 `account_holder_required` path already exists in `transport.ts:236`); goods-seller payee
   invitations arrive from AZOA, not from ArdaNova.
3. **AN-3 (Phase 5):** decide whether ArdaNova sells goods; if so, a commerce client beside
   `AzoaFiatRailGateway` against `/api/commerce/*`, and the refusal mirror extended with commerce codes.

**Securities-like surfaces (GC5, rev 5.1, M4).** ArdaNova's client carries token and money surfaces that GC5
(section 15) covers: `ardanova-client/src/server/api/routers/project-tokens.ts`,
`ardanova-client/src/server/api/routers/token-balances.ts` and `ardanova-client/src/server/api/routers/money.ts`
(paths checked present at `2e44d82`; whether each sells anything chargeable is not asserted here). No token,
share, ICO-like or crowdfunding sale from these or any other surface may be charged through the ArdaNova broker
binding (the shared Escherbridge account) without counsel approval recorded; until then the commerce API
refuses such order lines for broker bindings.

**Mirror track.** ArdaNova's `conductor/tracks/gated-commerce-and-azoa-settlement/` is the track that should
mirror this one (its plan's §1 covers payout and AZOA controller surfaces); AN-1..AN-3 belong there. No file
was created in the ArdaNova repository.

### 21.1 The two ArdaNova trees

| Tree | What it is | Evidence |
|---|---|---|
| `C:/Users/atooz/Documents/Escherbridge/ardanova` (GitHub `Escherbridge/Ardanova`) | **The live integration surface.** Deployed; its backend calls AZOA's fiat, hold and payout routes today (table above) | `origin/main` `2e44d82`, active through November 2026; card rail retired 2026-09-09 |
| `C:/Users/atooz/Programming/ArdaNova/` (multi-repo workspace; `arda-nova-core` = GitHub `JadeZaher/arda-nova-core`) | An **earlier, undeployed** multi-repo design. `arda-nova-frontend` is a stub (branch `dev`, no commits); `arda-nova-core` head `67c927d` dated 2026-07-27 | workspace `conductor/tracks/azoa-financial-engine-integration/` (2026-07-17) and `arda-nova-core/conductor/tracks/azoa_financial_engine_integration_20260727/` |

How they relate cannot be proven from the files: nothing found links one to the other. Read plainly, the
workspace is a July 2026 plan that the Escherbridge repo overtook; **this track treats the Escherbridge repo as
authoritative** and the workspace tracks as documents to bring in step so they do not mislead a later lane
(assumption A5-9, §22).

**Owner decision (2026-11-30): no Appwrite; ArdaNova's frontend is the existing Next.js app.** The live
integration surface is `ardanova-client` (Next 15, React 19, tRPC, next-auth, Prisma) with its BFF
(`ardanova-backend-api-mcp`) in `Escherbridge/Ardanova`. It already carries AZOA schema
(`ardanova-client/prisma/migrations/20260908030000_funding_intent_exchange`,
`20260909001000_economic_settlement_azoa_amounts`, `20261115000000_commercial_primitives_and_receipts`).
The workspace's `arda-nova-frontend` (SvelteKit + Appwrite README/TODO, branch `dev`, no commits) is
**superseded**, as is the SvelteKit topology in the workspace tech-stack files.

### 21.2 What the workspace "AZOA financial-engine integration" tracks assume that rev 5 changes

| Their assumption | Rev 5 | Where |
|---|---|---|
| ArdaNova runs its own Stripe collection: Stripe provider options, raw-body webhook verification, event/account allowlists, PaymentIntent/refund/dispute handling (core spec FR-3; core plan Phase 3; workspace plan Phase 2 "payment-provider adapter/webhook verification") | **No Stripe key on a partner** (O32 for Aevani/Glitxz, and ArdaNova is broker, O31/O33). Card money enters only through AZOA (unit-rail checkout today; `/api/commerce/*` from Phase 5). ArdaNova consumes AZOA outcomes, never Stripe events | O31-O33, §8.0 |
| AZOA is a generic engine with no partner concept; ArdaNova is just a caller with an idempotency key | ArdaNova is an **AZOA partner = sub-product** with a **broker credential binding** per environment (D58); every commerce money row carries its `sub_product_id` and `binding_id` | O28, §8.0 |
| Participants are payees implicitly via "AZOA settlement" | Sellers are **payees** (`commerce_payee` per (binding, subject, kind)) with their own connected account; the partner is not a payee | O29, §7.3a, §7.3b |
| Participant "readiness" is AZOA's normalized KYC/wallet readiness only | Payout readiness additionally follows the Stripe-account readiness rule (US, transfers active, nothing due, no disabled reason) and is per payee | §3.4, §7.3 |
| Payout destination is reachable by ArdaNova on the participant's behalf | The unit-rail payout account is per person and **first-party only** (403 `account_holder_required`); a tenant `GET` sees only readiness after F-R5-1; goods payouts use commerce payees | §7.3b |
| No brand on Stripe objects | AZOA stamps its brand on fiat objects from 2026-11-30T12:55:37Z and opens Stripe-managed-risk connected accounts | O36, O38 |

### 21.3 Exact edits to bring the ArdaNova tracks in step (for a follow-up lane; not applied here)

Live repo (`Escherbridge/Ardanova`):
1. `conductor/tracks/gated-commerce-and-azoa-settlement/plan.md` — add a section "AZOA commerce track rev 5
   (marketplace-commerce_20261128)" listing AN-1 (Phase 0a-i, tenant readiness projection in
   `AzoaCashOutClient.DestinationAsync`), AN-2 (Phase 0b, first-party payout setup hand-off), AN-3 (Phase 5,
   goods decision), each with the AZOA phase it follows and the rule in item 4 below.
2. Same file, §1 "Correctness and boundary controls" — add: ArdaNova never holds a Stripe key; payout
   destination setup is first-party at AZOA (`account_holder_required` is expected, not an error to retry).
3. `conductor/ARDANOVA-AZOA-INTEGRATION-CONTRACT.md` — add ArdaNova's identity as an AZOA partner
   (sub-product, broker binding, suffix `ARDANOVA`) and the F-R5-1 response change for tenant `GET
   /api/fiat/payouts/{id}/account`.

Workspace (`C:/Users/atooz/Programming/ArdaNova`):
4. `conductor/tracks/azoa-financial-engine-integration/spec.md` — front matter: `status: superseded` with a
   pointer to the live repo's `gated-commerce-and-azoa-settlement`; "Purpose": add that ArdaNova is an AZOA
   partner (sub-product) in broker mode; "Project funding and task bids": "approved payment or signing
   surface" becomes AZOA's hosted checkout only; "Launch acceptance": add no Stripe key in ArdaNova.
5. `conductor/tracks/azoa-financial-engine-integration/plan.md` — Phase 0 first task: record that the
   authoritative codebase is `Escherbridge/Ardanova`; Phase 2 task 2 ("payment-provider adapter/webhook
   verification") replaced by "consume AZOA payment outcomes; no payment-provider adapter in ArdaNova".
6. `conductor/tracks/azoa-financial-engine-integration/metadata.json` — `status` to `superseded`, add
   `superseded_by` naming the live repo track.
7. `arda-nova-core/conductor/tracks/azoa_financial_engine_integration_20260727/spec.md` — Overview: drop
   "Stripe collection"; **FR-3 Stripe ingestion: remove** (replace with "AZOA outcome ingestion: ArdaNova
   receives payment, refund and dispute outcomes from AZOA, never from Stripe"); FR-1: drop "unique
   PaymentIntent, Stripe event" correlations in favour of AZOA intent/receipt ids; FR-2: add per-payee
   payout readiness from AZOA (§3.4 rule) and first-party-only payout setup; add "partner = AZOA sub-product,
   broker binding" to the Overview.
8. `arda-nova-core/conductor/tracks/azoa_financial_engine_integration_20260727/plan.md` — **Phase 3 "Stripe":
   replace** all five tasks with: consume AZOA commerce/fiat outcomes, map `account_holder_required` and
   readiness-only status, prove no Stripe secret in configuration; Phase 5: add brand-stamped objects and
   the F-R5-1 response to the live-host contract fixture.
9. `arda-nova-core/conductor/tracks/azoa_financial_engine_integration_20260727/metadata.json` — `status` to
   `superseded` (or `pending` with a `blocked_by` on the live repo track), add
   `cross_repo_refs: ["marketplace-commerce_20261128"]`.
10. `arda-nova-frontend/README.md` and `arda-nova-frontend/TODO.md` (untracked, no commits) — replace the
    SvelteKit + Appwrite plan with a pointer: "Superseded (owner, 2026-11-30): ArdaNova's frontend is
    `ardanova-client` (Next.js) in `Escherbridge/Ardanova`; no Appwrite."
11. `conductor/tech-stack.md` — line 7 "TypeScript/SvelteKit for the web client" -> "Next.js
    (`ardanova-client`, tRPC, next-auth, Prisma) in `Escherbridge/Ardanova`"; line 21 topology ->
    `Next.js ardanova-client -> BFF (ardanova-backend-api-mcp) -> AZOA`, dropping direct Stripe.
12. `arda-nova-core/conductor/tech-stack.md` — line 13 "Frontend: SvelteKit and TypeScript" -> Next.js
    `ardanova-client`; line 23 topology as item 11.
13. `arda-nova-core/conductor/tracks/deployment_readiness_green_20260727/spec.md` — line 30 "A minimal
    SvelteKit UI" -> "the `ardanova-client` Next.js UI".
No Appwrite reference was found in any workspace conductor track besides the frontend stub; SvelteKit appears
only at the lines in items 11-13.

### 21.4 Keep-in-step rule (standing)

Every phase of this track has two extra exit criteria: (1) the ArdaNova live repo's mirror track
(`gated-commerce-and-azoa-settlement`) is updated with what the phase changed for ArdaNova (§21 "What each
phase changes"), and (2) ArdaNova's affected flows (funding checkout, cash-out and payout setup, and from Phase
5 any goods flow) are run end to end against the phase's build by the phase's QA lane. A phase without both is
not done.

### 21.5 Owed by the AZOA side (ArdaNova findings, 2026-11-30)

Recorded from the ArdaNova side on 2026-11-30; AZOA has not yet answered any of these.

- (a) "No custodial account" is HTTP 404 with a null code and the identifier only in the message text (`TENANT_NOT_FOUND: ...`). AZOA should send the code in its own field.
- (b) The `azoa-sdk` money gate (`deriveAccountGate`) labels any account without identity/KYC as "unavailable" even when no reason is given, so a partner must wrap it. AZOA should return a setup state when not ready and no unavailable reason.
- (c) The node has no treasury balance read (only `POST api/projects/treasury/resolve`), so no partner can reconcile its books against the node.
- (d) The ArdaNova tenant has not completed business verification, so `POST /api/fiat/price-schedule` answers 403 `KYB_REQUIRED` and ArdaNova's on-ramp has no registered price.
- (e) Whether the release-mandate route exists is being checked by an ArdaNova slice with a hard date of 2026-12-23.
- (f) ArdaNova will launch as a Colorado limited cooperative association and keeps an investor member class (owner decisions 2026-11-30). This bears on which legal entity the AZOA tenant should be verified as.
- (g) AZOA scopes exchange idempotency per API key (`Helpers/ExchangeHoldSourceIdentity.cs:10-11`, `Managers/ReserveExchangeManager.cs:129-131`, `:246-254`), so a partner that rotates its key can have an already-admitted exchange admitted again and cannot read the old key's receipt. The fix owed is tenant-scoped idempotency or cross-key receipt reads; behaviour unchanged in the hold-terms PR.
- (h) Before the hold-terms PR, a release mandate that passed `expiresAt` unexecuted stayed `Active`, kept `HoldLedger.ActiveReleaseMandateId` set and so blocked every new offer for that hold (`HoldReleaseMandateService.Execution.cs:24` refused execution, `HoldReleaseMandateIdentity.cs:17` refused the offer). That PR adds a terminal `Expired` status and frees the hold; until it is deployed a partner's only recourse is `POST api/hold-release-mandates/{id}/revoke` with owner authority (no acting tenant, unrestricted key).
- (i) Revoke needs a direct owner credential with no tenant; a partner holding only a tenant-bound or scope-restricted key can offer and accept a release mandate but never revoke it, and revoke does not free a hold whose release transfer is already claimed (recovery is command reconciliation).

## 22. Revision 5 assumptions and findings

Assumptions (stated, not owner questions; each with default and reversal cost):

| # | Assumption | Default | Reversal cost |
|---|---|---|---|
| A5-1 | AZOA itself as a partner (O31) means a broker binding for AZOA's own sub-product only when AZOA sells goods; nothing in Phase 0a-i registers it | not registered | Low: a registration row |
| A5-2 | *Promoted in rev 5.1 to owner decision **O35a** (§2), awaiting owner confirmation; plan question **Q4**.* Default stated there: find-first before ANY `awaiting_credentials` resume; revocation reason `rotated` or `leaked`, default `leaked`; `leaked` also needs operator acknowledgement of the reconciled list | `leaked` default | Low: a reason column and a gate on resume; removing it is a config change |
| A5-3 | O32's removal lanes close every in-flight Glitxz/Aevani direct-Stripe payout, refund and lot before their code is deleted; Phase 8's "legacy lots finish on the legacy path" therefore has no legacy path, and Phase 8 becomes data import + artist re-onboarding. Days kept at 5 until the removal lanes report | 5 days kept | Low: Phase 8 days shrink when the lanes report |
| A5-4 | Own-keys payees are opened with the same Stripe-managed controller shape as broker payees (O36), so negative payee balances are Stripe's, not the partner's | same shape | Medium: a per-binding controller option and its loss accounting |
| A5-5 | A refused transfer reversal (O36) posts the distinct ledger kind `reversal_shortfall` (rev 5.1, H3), not `connect_collection`; `connect_collection` keeps its Stripe meaning and `connect_collection_transfer` maps to it (§9.11) | distinct kind | Low before Phase 2 ships |
| A5-6 | The F-R5-1 tenant projection is `{available, accountOpened, readyToReceive, statusMessage}` (rev 5.1, C2); `statusMessage` is a generic partner-safe sentence; details-submitted, outstanding-requirement count, setup URL and its expiry are withheld. Field names follow the existing `PayoutAccountStatus` | minimal | Low: add fields later |
| A5-7 | ArdaNova sells no goods until it decides otherwise (AN-3); phase one gives it a binding and payees, not a storefront | no storefront | Low |
| A5-8 | The commit citations in §3.4 (other repositories) are taken as given; they were not opened from here | as given | none |
| A5-9 | `Escherbridge/Ardanova` (Next.js `ardanova-client` + BFF) is the authoritative ArdaNova — frontend confirmed by the owner 2026-11-30; that the workspace's `arda-nova-core` .NET track is also superseded is the assumption (§21.1) | live repo authoritative | Low: if `arda-nova-core` is revived, §21.3 items 7-9 become "align" rather than "supersede" |

Rev 4 inconsistencies found and fixed by rev 5: §5 and §7.3 said `losses.payments = application` while main
(#28) and O36 use `stripe`; RUNBOOK still described own accounts as a follow-on track and did not record D58;
`metadata.json` P0a-i-s4 listed `Services/Commerce/Credentials/` twice; plan Phase 0a-i and Phase 3 still say
`node_send_slot` though §9 replaced it with `account_send_slot` (the broker account's row; names reconciled in
the plan); `metadata.json` `branch` named the rev 4 branch.
