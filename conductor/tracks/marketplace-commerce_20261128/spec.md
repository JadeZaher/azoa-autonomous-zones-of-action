---
type: spec
track_id: marketplace-commerce_20261128
title: "Marketplace commerce: card checkout, order splits, refunds, disputes and payouts for tenant stores"
status: pending
supersedes_decision: D45
decision: D56
revision: 2 (2026-11-28, after critic / security / Stripe fact-check sweep)
---

# Track Specification: Marketplace commerce

## 1. Goal

AZOA takes card payments for goods for its tenant products, splits each order between sellers/artists,
the platform (the tenant) and affiliates, handles refunds and disputes, and pays out. First two tenants:
**Aevani** (multi-seller goods store) and **Glitxz** (timed art auctions; print-on-demand).

This reverses **D45** ("the AZOA rail is the fiat<->platform-unit on/off-ramp, not project checkout";
`docs/FIAT-RAIL.md` "What is NOT yet built", last bullet). The reversal is **D56** in
`conductor/RUNBOOK.md` §3, which also records the narrower alternative that was considered and not chosen.
D43 (AZOA owns the Stripe rail, no sidecar) and D44 (token-native; fiat is only on/off-ramp *for units*)
still bind: this track adds a second, separate **goods rail**; it does not make fiat a unit rail.

Revision 2 narrows the track. Group bids, the notary ownership record, the POD owner-share switch,
memberships and delegated administration beyond the acting-authority seam move to named follow-on tracks
(§18). The owner decisions in §2 are unchanged; only their scheduling moves.

## 2. Owner decisions encoded (2026-11-28)

| # | Decision | Where it lands |
|---|---|---|
| O1 | AZOA runs commerce for both products, checkout included; supersedes D45 | §1, D56 |
| O2 | Each tenant keeps its **own** Stripe account as merchant of record (MoR); AZOA acts on it with tenant-scoped restricted keys and tenant-scoped webhook endpoints | §5, §8, launch gate GC0 (§15) |
| O3 | Aevani money policy, all as tenant configuration | §6 |
| O4 | Glitxz: soft-close timed auctions, card holds, group bids, notary ownership record, POD owner share (counsel first), Glitxz-only resale royalties, memberships | §12; group bids, notary, owner share, memberships -> follow-on tracks (§18) |
| O5 | Sign-in via AZOA OIDC (other session); one KYC/KYB/AML provider per node (Identomat) | §14 |
| O6 | Return URLs only for registered partner hosts | §11 |
| O7 | Commerce tenants are provisioned dynamically (self-serve after KYB); a tenant may be administered by another tenant under a delegation grant designed elsewhere | §7, §10 (seam); self-serve lands in Phase 0b |
| O8 | Unrecoverable seller debt: tenant absorbs after N days (default 180, tenant-configurable) and the seller is suspended | §9.5 |
| O9 | Auction capture failure: group members have 24 h to cover a shortfall; otherwise, and for single winners, a second-chance offer to the next bidder | §12.3 (single winner); group cover -> follow-on |
| O10 | Dispute fee: tenant carries it, except the seller carries it when the dispute is lost for non-delivery | §9.4 |
| O11 | Tax v1: Stripe Tax on the tenant's own Stripe account for all tenants; tenant-supplied amounts out of v1 | §16 |
| O12 | Aevani affiliates are identity-verified (KYC) at first payout | §6, §14 |
| O13 | POD owner share before counsel: not computed at all; print sales split artist + platform only | §12.5 |
| O14 | Delegate refunds: alone only up to a per-grant cap set by the client tenant; above it the client's step-up | §10.4 (made cumulative) |
| O15 | Key custody v1: separate versioned KEK in a sealed Railway variable behind `IKeyWrapper`; move to a cloud key vault when the first tenant reaches `established` | §8.1 |
| O16 | Lots: 96 h continuous-hold by default, at most 6 h total soft-close extension; longer lots (up to 7 days) opt-in per tenant via the re-authorisation path | §12.1, §12.4 |
| O17 (revised) | Countered dispute fee follows the received-fee rule: seller carries it when the dispute is lost for non-delivery, otherwise the tenant; Stripe returns it on a win. "Sellers own the dispute" | §9.4 |
| O18 | Lost dispute, any reason: both Stripe fees (received, countered) become the seller's debt, split by seller share; won: tenant keeps the non-returnable received fee, Stripe returns the countered fee; fees sit on the tenant loss account while open. Node operator: Escherbridge | §9.4, §10.4 |

## 3. Grounding: what exists today, and what does not

Verified against the worktree at `70a22952`.

| Exists | Path | Reused how |
|---|---|---|
| `StripeCredentials(ApiBaseUrl, SecretKey, Timeout)` record and the Bearer HTTP adapter | `Providers/Fiat/StripeGateway.cs:11`, `:250-255` | Moved to the neutral namespace (§3.2); credential **source** for commerce is per tenant. Node-wide keys are never used for commerce. |
| Creation fence: claim row -> version-CAS fence -> claim-bound key `<prefix><rowId>-<creationToken>` -> attach with token | `Providers/Fiat/AGENTS.md` §creation-fence (steps 1-5, lines 15-32), `Providers/Fiat/FiatHostedCreation.cs` | Moved to the neutral namespace; commerce **uses the token form** (I1). |
| Connect transfer create | `Providers/Fiat/StripeConnectGateway.cs:305-378` | Shape only. It hardcodes `transfer_group = "azoa-payout-" + PayoutId` (`:329`) and only `metadata[azoa_intent_id]` (a compact Guid, `:324-327`); `StripeTransferRequest` (`:76-92`) has no `source_transaction`, group or free metadata. Commerce needs new parameters (§3.1). |
| Transfer reversal | `Providers/Fiat/StripeTransferReversal.cs` | Pattern for the debt reservation protocol (§9.7). |
| Refund gateway with list-by-PI | `Providers/Fiat/IStripeRefundGateway.cs` | Refund find-first; moves to neutral namespace. |
| PaymentIntent / dispute **reads** | `Services/Fiat/Reversal/StripeReversalFactSource.cs:145-175` | Read shape only. No code creates, captures or cancels a PaymentIntent, or calls `/v1/balance` or `/v1/events`. |
| Signed webhook inbox | `Controllers/StripeWebhookController.cs`, `Services/Fiat/StripeWebhookInbox.cs` | Pattern copied with three deliberate differences (§8.5): wrong-mode events are ignored with 2xx, not 4xx (`:130-140` returns 400); one secret per endpoint, no fallback to a second secret (`:90-104`); rate limit partitioned by `endpointId`, not client IP (`Program.cs:847-849`). |
| Connected-account onboarding with claim metadata | `Services/Fiat/OffRamp/PayoutAccountService.cs` | **Not reused** (it is unit rail; the §15 architecture test forbids `OffRamp*`). Commerce writes its own onboarding service that copies its claim-metadata fence. |
| Tenant authority | `Helpers/TenantAuthority.cs:11-25` | **Not sufficient**: a tenant is a user id and its authority is any active API key with `tenant:provision`. Commerce money actions need human roles (§10.1). |
| Secret envelopes | `Services/Webhooks/WebhookSecretProtector.cs` -> `WalletKeyService.EncryptSecretEnvelope`; key = `SHA256(AZOA:WalletEncryptionKey)` (`Services/Signing/WalletKeyService.cs:27-35`) | **Not reused.** Same key protects custodial wallets; commerce gets its own key hierarchy (§8.1). |
| Exception sink | `Core/Diagnostics/JsonlExceptionLogger.cs:48-83`, `RedactionFilter.cs` (key-name redaction only) | Needs value-pattern redaction (prerequisite, §3.3). |
| Runtime DB role | Database-scoped `EDITOR` (`docs/NODE-HOST.md:130`) | Table permissions do not bind it: "immutable"/"append-only" are code conventions plus a hash chain (I13). |
| Write-conflict handling | `Providers/Stores/Surreal/SurrealNativePreparationStore.cs:25` catches only unique violations; `SurrealFungibleCreationStore.cs:361` has a private `IsConflict` | No shared helper. Prerequisite (§3.3), I11. |
| AML read | `KycAmlStreams.Effective(lineage)` (`Services/Kyc/KycScreeningSources.cs:162`) | Payee eligibility reads AML only through it. |
| Node identity key | `Services/Conformance/ProtectedFileNodeIdentityKeyService.cs` (P-256, `Rotate()` continuity signatures) | Not used in this track (notary moved to a follow-on, §18). |
| `IStepUpGuard` | **not on this branch**: it lives in `Services/StepUp` on `feat/oidc-provider` (unmerged); contract in identity-tenancy.md §13/§13.1. OIDC signing keys use their own data-protection purpose; nothing there reads `Jwt:Key` or the wallet key | Phase 0a stubs the seam (§10.2); **Phase 0b's never-alone enforcement and Phase 3 (payout approval at scale) are blocked on its merge** for live use. |
| SDK money surface | `sdk/azoa-wallet/src/money/{commercial,request-key,flows}.ts` | New `commerce` module; amounts validated `Number.isSafeInteger && > 0` client-side (today `amountMinorUnits: number` is unchecked, `commercial.ts:67`). |

Reference implementation whose invariants are requirements: Aevani store
`plantcommerce/plantapp/src/lib/server` (`AGENTS.md` §Seller ledger vocabulary, §Refunds on multi-seller
orders, §Lock order, L2 at line 101). Glitxz today: `frontend-starters/glitxz/apps/web/src/lib/stripe.ts`
(manual-capture PaymentIntents, `transfer_group: auction_<id>`, SC&T to the artist) — not re-checked in
this revision.

### 3.1 Gateway extensions (new adapter work, costed in Phase 0a/6)

All in the neutral namespace (§3.2), commerce-only callers; unit-rail behaviour stays byte-identical.

| Endpoint / parameter | Used by |
|---|---|
| Transfer create with caller-supplied `transfer_group`, free-form `metadata[...]`, optional `source_transaction` | payout instructions (§9.8) |
| Transfer list by `transfer_group` with metadata match | find-first (I2) |
| Checkout Session create with `payment_intent_data[transfer_group]`, `automatic_tax`, `expires_at` | orders (§5) |
| PaymentIntent create (`capture_method=manual`), confirm data for 3DS, capture (`amount_to_capture`), cancel; Tax Calculation hook on capture | auctions (§12) |
| `GET /v1/balance` reading `available[].source_types.card` and `connect_reserved` | float reservation (§9.8) |
| `GET /v1/events` (platform) and per-connected-account listing with `Stripe-Account` | events reconciler (§8.5) |
| Refund create with `metadata[azoa_refund]`; refund retrieve (`pending`/`failed`) | §9.3 |
| Account create (controller properties), Account Link create, account retrieve (capabilities, requirements) | payee onboarding (§7.3) |

### 3.2 Neutral Stripe namespace

The shared Stripe HTTP adapter, `StripeCredentials`, the refund/transfer/reversal adapters and
`FiatHostedCreation` (renamed `StripeCreationFence`) move to `Providers/Stripe/**`. Both rails depend on
it; the §15 architecture test asserts commerce references only `Providers/Stripe/**` and never
`Providers/Fiat/**` or `Services/Fiat/**`, and the unit rail never references `Services/Commerce/**`. The
move is a pure rename for the unit rail (its tests are the regression proof).

### 3.3 Prerequisites from `feat/commerce-groundwork` (not re-planned here)

A separate branch is building, and this track depends on: (a) the **fake Stripe fixture** (HTTP fake behind
`ApiBaseUrl` honouring idempotency keys, list filters and crash injection); (b) a **single tenant-authority
resolver**; (c) the **write-conflict retry helper** (I11), applied to `SurrealNativePreparationStore`; (d)
**value-pattern redaction** (`rk_`, `sk_`, `whsec_`, `pi_..._secret_`) in `RedactionFilter` and the
exception sink. Phase 0a cannot start its flow tests until (a), (c) and (d) merge. This track adds commerce
scenarios to the fixture (holds, balance source types, events listing) but not the fixture itself.

## 4. Invariants (requirements, not suggestions)

- **I1 Claim before send, token-bound key.** A durable `pending` claim row exists, committed, before any
  Stripe create. The idempotency key is `azoa-cx-<kind>-<rowId>-<creationToken>` exactly as the creation
  fence (`Providers/Fiat/AGENTS.md` step 4). Why the token: a claim that Stripe refused is re-opened as a
  **new incarnation with a new token**, so it never replays a key Stripe already rejected (AGENTS.md:63);
  a crash retry of the same incarnation replays the same key. The token is a property of the row, never of
  the request.
- **I2 Find-first reconciliation.** A pending row older than `StaleClaim` (default 10 min) or the 23 h
  replay window is reconciled at Stripe (by `transfer_group` + `metadata[azoa_row]`, PI id, or refund list)
  **before** any create. A Stripe object found is adopted even past the key window.
- **I3 One reader.** Every balance comes from `ICommerceBalanceReader`, filtered by `(tenant_id,
  environment)`. An architecture test forbids aggregating `commerce_ledger_event` anywhere else.
- **I4 Explicit event types.** Credits never reuse a debit type with a flipped sign and always name the row
  they undo (`credits_event_id`).
- **I5 Reserved vs nettable debt.** Debt under a live `debt_reservation` (§9.7) is never nettable. Only
  `nettableDebt` is subtracted from a batch.
- **I6 Money switches off by default.** Absent setting = off; unset number = the path refuses.
- **I7 Idempotency keys derive from ledger row ids and their creation token**, never from bodies or clocks.
- **I8 No DB transaction spans a Stripe call.** Exclusion across a Stripe call is by claim rows (§9.7), not
  held locks.
- **I9 Body is never an authority.** Webhook payloads are triggers; every amount, status and account is
  re-read from Stripe. Architecture test: no handler reads amount, status or account from
  `event.data.object`.
- **I10 Lock order** `commerce_order` -> `commerce_earning` -> `affiliate_commission` -> `payee_account`,
  as version CAS in that order; no path reaches upward.
- **I11 Write conflict = re-read and bounded retry.** Every claim/CAS write classifies a SurrealDB
  transaction write conflict through the shared helper (§3.3c): re-read, re-decide, retry up to N (default
  5, jittered), then a typed `busy` refusal. A unique violation remains "someone else won; adopt". Every
  concurrency flow test must provoke a **real write conflict** (two writers on one record in overlapping
  transactions), not only a unique violation.
- **I12 Environment partition.** Every money row carries `environment` (`test|live`); every query, the
  reader, batch build and webhook dispatch filter by it. A test-mode event can never create or move a live row.
- **I13 Tamper evidence, not role enforcement.** The runtime role is `EDITOR`; append-only and immutable
  are code conventions. `commerce_ledger_event` (per payee) and `commerce_policy` (per tenant) carry
  `prev_hash` + `hash`; a reconciler recomputes chains and, on mismatch, freezes batch build for that
  tenant and alerts.
- **I14 Tenant scope on every read.** Every repository method takes `tenantId` and puts it in the `WHERE`;
  record ids for orders, refunds, batches and lots are random; architecture test forbids commerce queries by
  record id alone. Unknown and disabled ids both 404.

## 5. Payment model and charge type

**Separate charges and transfers (SC&T) on the tenant's own Stripe account for every split case.** Payees
are connected accounts **of the tenant's platform**, created with **controller properties**, not the legacy
Express/Custom types: `controller.losses.payments = application` (the tenant bears negative balances, which
Stripe requires for SC&T), Stripe-hosted onboarding and dashboard (`controller.stripe_dashboard.type =
express`), `requirement_collection = stripe`. Accounts v1 API (Accounts v2 cannot be used with OAuth, which
is the fallback in GC0; v2's thin events are therefore not needed).

| Option | Fit |
|---|---|
| Direct charge on the seller's account | Seller would be MoR; contradicts O2. Rejected. |
| Destination charge | One destination per charge; cannot split across sellers + affiliate or hold after delivery. Rejected. |
| **SC&T** | Multi-seller, delayed release, batch netting, affiliates, clawback. **Chosen.** |

Per case:
- **Goods order (Aevani, Glitxz POD):** hosted Checkout Session (`mode=payment`, automatic capture,
  `automatic_tax[enabled]=true` with `liability[type]=self`), `payment_intent_data.transfer_group =
  cx-order-<orderId>`. Batch transfers span many charges, so they do not use `source_transaction` and draw
  from the card-source available balance -> float reservation (§9.8). The tenant's own automatic payout
  schedule must leave the float; the onboarding checklist recommends a manual or delayed schedule.
- **Auction (Glitxz):** manual-capture PaymentIntent per leading bid (§12.2).
- **Memberships:** follow-on track (§18).

Hold validity (Stripe docs, checked 2026-11-28): card-not-present Visa 7 days customer-initiated, **4 days
18 hours merchant-initiated**; Mastercard, Amex, Discover 7 days. Stripe and the networks classify CIT/MIT
from signals, not API parameters, so the design assumes the **4d18h** worst case. The PaymentIntent's
`capture_before` is the **only** authority. Extended authorisation (30 days) requires IC+ pricing, is
CIT-only and network-limited; **not used in v1**. Overcapture and incremental authorisation also need IC+
and are **not used**: holds are sized so capture never exceeds them (§12.2).

## 6. Tenant policy: configuration and versioning

`commerce_policy` — immutable by convention + hash chain (I13); unique `(tenant_id, version)`. A change
writes a new version; `commerce_tenant.active_policy_version` points at it (CAS). Every order pins
`policy_version` + `policy_hash`; splits are frozen into `commerce_allocation` at payment, so a policy change
never rewrites past orders.

| Field | Aevani | Notes |
|---|---|---|
| `platform_fee_bps` + `platform_fee_base` | 800, `item_price` | |
| `shipping_to` / `shipping_refund_recovery` | `seller_full` / `from_receiving_seller` | |
| `tax_in_seller_balance` | `false` (fixed) | |
| `hold_after_delivery_days` / `auto_deliver_after_shipment_days` | 14 / 14 | |
| `affiliate.rate_bps`, `base`, `attribution_days` | 250, `item_price`, 60 | |
| `affiliate.exclude_self_purchase`, `exclude_own_products`, `restore_on_dispute_won` | true, true, true | |
| `clawback_after_payout` | `net_later_batches` | never invoiced |
| `dispute_fee_bearer` | `seller_on_any_loss` (O10, O17, O18) |
| `dispute.evidence_deadline_hours` | 96 | seller evidence due to the tenant; must end before Stripe's response deadline | both fees to seller(s) on any loss (O18) |
| `debt_writeoff_after_days` | 180 | values >180 do not delay Stripe's own collection |
| `payout.affiliate_minimum_minor` | 5000 | |
| `payout.approval_threshold_minor` / `step_up_required` | 0 / true | every batch needs approval (stated default for all tenants) |
| `payout.float_reserve_minor` | unset until owner sets it | unset = no batch sends |
| `payee.cooling_off_hours` | 72 | new payee / changed external account not payable before it |
| `order.min_amount_minor`, `order.max_amount_minor`, `refund.max_amount_minor` | 500, 500000, = order | min slows card testing |
| `fulfilment.tracking_required_above_minor_for_new_sellers` | 10000 | "new" = fewer than N delivered orders |
| `identity.affiliate` / `identity.seller` | `kyc_at_first_payout` / `kyb_at_approval` | |

Trust-tier ceilings (§7.2) bound several of these; a policy value above the tenant's tier ceiling is
refused at activation. Policy activation is an `owner` step-up action (§10.3).

## 7. Tenants

### 7.1 Tenants are data

A commerce tenant is a `commerce_tenant` row. **Phase 0a:** created by a node-operator route for one tenant
(Aevani). **Phase 0b:** self-serve after KYB approval (O7). Credentials, endpoints, policy, partner hosts,
switches and gate evidence are rows keyed by `tenant_id`; no per-tenant env variable or deploy. Behaviour
is switched by `commerce_tenant.capabilities` (`goods`, `auctions`, ...), never by product name (there is no
`product` field). Architecture test forbids tenant ids and product names as literals in `Services/Commerce`.

### 7.2 Trust tier (node-set, tenant cannot raise)

`commerce_tenant_trust` (written only by the node operator): tier (`new|established|trusted`) with ceilings
on daily charge volume, daily payout volume, new payees per day, a per-tenant transfer velocity ceiling,
`min_days_before_first_payout` (new: 7), "no same-day pay-in-to-payout", and Checkout rate limits per buyer
and per IP. The ceilings live outside tenant policy so a compromised tenant admin, delegate or AZOA policy
path cannot raise them. Promotion is an operator action with evidence.

### 7.3 Payees

A payee is eligible to receive a transfer only when all hold: identity (KYB/KYC) approved; AML
`Effective == NO_HIT`; the connected account's `transfers` capability `active` and payouts not disabled
(re-read from Stripe at batch build); past `cooling_off_hours` since creation **and** since the last
external-account change; not suspended or on hold. `account.external_account.created/updated` and
`account.updated` events put the payee on hold for the cooling-off period and notify payee and tenant.
**Account Links** (onboarding and `account_update`) are delivered only to the payee's verified session or
email, never returned to an admin or delegate.

### 7.4 Circuit breaker

`commerce_tenant.circuit` (`closed|open|half_open`, reason, since). Opens on: Stripe 401/403 with the money
key, `account.application.deauthorized`, the tenant platform account restricted (`account.updated`
requirements past due / charges disabled), or the idle-key limitation (§8.2). While open, workers skip the
tenant (no retry storm), webhooks are still stored but not dispatched (2xx), and the tenant admin and node
operator are alerted. A payee-level equivalent: a restricted payee account fails its instruction, the
amount returns to payable (the `transferred` event is never written), and the payee goes on hold.

### 7.5 Offboarding

Switches off -> cancel open holds and unsent batches -> drain or fail in-flight instructions via find-first
-> revoke credentials and wipe ciphertext -> tenant deletes its webhook endpoints in the Dashboard (AZOA
records confirmation) -> ledger retained read-only with chains intact.

## 8. Credentials and webhooks

### 8.1 Key hierarchy (`CommerceSecretProtector`)

Not `WalletEncryptionKey`. Envelope encryption: each secret row gets a fresh 256-bit data key (AES-GCM);
the data key is wrapped by a **commerce key-encryption key (KEK)** identified by `kek_id` + version stored on
the row. Associated data = `tenant_id|environment|revision|purpose` (purposes `stripe-rk-onboarding`,
`stripe-rk-money`, `whsec`), so a ciphertext moved to another row or purpose fails authentication.

What "KMS" means on Railway, honestly: Railway has no KMS. Options: (1) a cloud KMS (AWS KMS / GCP KMS)
called over the network to wrap/unwrap data keys — key never leaves the KMS, costs a cloud account, IAM
credential and a network dependency on every resolve; (2) HashiCorp Vault transit — same property, plus a
service to run; (3) a **dedicated, versioned KEK in a Railway sealed variable** (`Commerce__Kek__v1`,
`Commerce__Kek__Active=v1`), distinct from every other secret. **Chosen: (3) for v1**, behind an `IKeyWrapper`
seam so (1) can replace it under D27/D36 without data migration (re-wrap only). It keeps the key out of the
database and out of the wallet key's blast radius (DB dump + `WalletEncryptionKey` no longer yields Stripe
keys). It does **not** protect against a full compromise of the API process or Railway project; that is a
stated residual risk, and the trigger for option (1) is the first tenant past the `established` tier.

Only the in-process resolver decrypts; no reveal route, no admin route. KEK rotation: add v2, re-wrap data
keys in a worker, retire v1. Tests: wallet key cannot decrypt a commerce row and vice versa; a row copied to
another tenant fails; after KEK rotation existing credentials still resolve and pay.

### 8.2 Restricted keys

**Two keys per tenant per environment** (tenant creates them in its Dashboard and pastes them; Stripe shows
a restricted key only once):
- **Onboarding key:** Accounts write, Account Links write; read Accounts.
- **Money key:** Checkout Sessions, PaymentIntents, Refunds, Transfers, Transfer Reversals write; Disputes
  write (evidence; file-upload permission name unverified — Phase 2 checks it); read Balance, Charges,
  Events, Payouts, Tax Calculations.
- Neither key has `webhook_write` (Stripe treats it as administrative); no Billing write.
- The documented minimum if a tenant refuses two keys: one key, with the onboarding permissions disabled
  after payees are onboarded, recorded as a GC1 exception.
- **Never tag the key as an autonomous agent key** (Stripe would put payouts/refunds under approval rules).

Registration: refuse `sk_`; key prefix must match `environment` (`rk_test_`/`rk_live_`) at registration and
on every resolve; call `GET /v1/account`, pin `stripe_account_id`; **global unique `(environment,
stripe_account_id)` over non-revoked credentials** (one Stripe account, one tenant); node operator compares
the account business profile with the approved KYB entity before GC1. Every Stripe response's account is
checked against the pin, failing closed. The resolver takes `(tenantId, environment)` from the command's
durable row, never ambient state; no client caching across tenants.

Rotation: register revision N+1 -> verify -> **refuse unless its account equals the pinned account** -> N
`retiring` -> after the window `revoked`, ciphertext wiped. In-flight claims are unaffected (keys are
per account, not per API key).

Idle limitation: Stripe may limit a key unused for transfers/payouts for 180 days. A health check
(`GET /v1/balance` plus a capability probe) runs daily; failure opens the circuit (§7.4) and tells the
tenant to restore access in the Dashboard.

### 8.3 Redaction and leak sentinel

`TenantStripeCredentials.ToString()` is redacted; HTTP-client request logging is banned on the Stripe named
client (architecture test); value-pattern redaction (§3.3d) covers `rk_`, `sk_`, `whsec_` and PaymentIntent
`client_secret`. Sentinel test: run the Phase 0a slice with `rk_test_SENTINEL…`, inject a Surreal failure
during registration and a Stripe 401, then grep every sink (structured logs, `logs/exceptions/*.jsonl`,
problem details, spans, inbox `raw_body`, audit rows): zero hits.

### 8.4 Webhook endpoints

The tenant creates endpoints **in its Dashboard** and pastes the signing secret (no `webhook_write`). Two per
tenant per environment: account events and Connect events, both at `POST
/api/commerce/webhooks/stripe/{endpointId}` (`endpointId` random; constant-time lookup). Stripe allows at
most **16 endpoints per account**; the tenant's own and Glitxz's legacy endpoints count. Secret rotation is
create-new / delete-old (Dashboard "roll" also works and yields two `v1` signatures for up to 7 days); the
endpoint row holds current + previous secret with an expiry.

### 8.5 Webhook routing

1. Unknown or disabled `endpointId` -> 404. Known, secret unconfigured -> 500.
2. Verify with **that endpoint's** secret only.
3. **Wrong mode:** a live endpoint also receives test events. `livemode` != endpoint environment -> store
   as `ignored_wrong_mode`, 2xx, **no alarm**.
4. `event.account` (Connect) must be a payee of the same tenant **and** the re-fetched object's owning
   account must match the pin; else `rejected_cross_tenant`, 2xx, alert.
5. Inbox unique `(tenant_id, environment, stripe_event_id)`; duplicate = 2xx no-op. Rate limit partitioned
   by `endpointId`.
6. Ordering never assumed: re-fetch with the money key; monotone CAS transitions.
7. Inquiries: `charge.dispute.created` with a `warning_*` status does not reverse earnings (§9.4).
8. **Reconciler:** lists `GET /v1/events` since the per-tenant cursor **and** per connected account with
   `Stripe-Account` (platform listing excludes connected-account events). Events are retrievable for 30
   days: a cursor older than 25 days triggers a full find-first sweep over open claims instead of events.
   Never creates from an event.
9. Operator replay route re-dispatches a stored event.

The unit-rail endpoint `/api/fiat/webhook/stripe` is untouched.

## 9. Data model

SurrealDB SCHEMAFULL. Every money row has `tenant_id`, `environment`, `*_minor` as `int` with `ASSERT $value
>= 0` (or `> 0` where zero is meaningless) and an upper bound, `currency` with `ASSERT $value = 'USD'`.
Server arithmetic is `checked`.

| Table | Key fields | Uniqueness / guarantee |
|---|---|---|
| `commerce_tenant` | tenant_id, capabilities, active_policy_version, circuit, switches snapshot | unique tenant_id |
| `commerce_tenant_trust` | tenant_id, tier, ceilings, set_by (operator) | unique tenant_id |
| `commerce_tenant_role` | tenant_id, user_id, role (`support` only) | unique (tenant_id, user_id, role) — `owner`/`finance_approver` are **not** commerce rows; they live in identity's `tenant_membership` (§10.1) |
| `commerce_policy` | tenant_id, version, json, hash, prev_hash | unique (tenant_id, version); hash chain |
| `commerce_catalog_item` | tenant_id, environment, product_ref, payee_id, unit_minor, tax_code | unique (tenant_id, environment, product_ref) — prices are AZOA rows; AZOA never fetches a tenant URL |
| `commerce_payee` | tenant_id, environment, kind (`seller|artist|affiliate`), subject_user_id, stripe_account_id, identity_status, status, payable_after | unique (tenant_id, environment, kind, subject_user_id); unique (environment, stripe_account_id) |
| `commerce_order` | tenant_id, environment, buyer_user_id, request_key, request_hash, policy_version, policy_hash, status, totals | unique (tenant_id, environment, request_key); same key + different `request_hash` refused |
| `commerce_order_line` | order_id, line_no, kind (`item|shipping|tax|discount`), payee_id, product_ref, qty, unit_minor, amount_minor, fulfilment, carrier_ref, shipped_at, delivered_at, delivered_by (`buyer|carrier|auto`) | unique (order_id, line_no) |
| `commerce_payment_claim` | order_id, attempt, creation fence fields | unique (order_id, attempt); at most one non-terminal attempt per order (claim slot `order_payment_slot(order_id)`) |
| `commerce_payment` | order_id, claim_id, stripe_checkout_session_id, stripe_payment_intent_id, stripe_charge_id, amount_minor, captured_minor, refunded_minor, status | unique claim_id; unique (tenant_id, environment, stripe_payment_intent_id) |
| `commerce_allocation` | order_id, line_id, party (`payee|platform|affiliate|tax|processor_fee|royalty`), payee_id, amount_minor | unique (line_id, party, payee_id); written once at `paid`; sum == captured (asserted) |
| `commerce_earning` | tenant_id, environment, payee_id, order_id, line_id, net_minor, release_at, status | unique (line_id, payee_id) |
| `commerce_ledger_event` | tenant_id, environment, scope (`earning|payee`), earning_id?, payee_id, event_type, amount_minor, reference, credits_event_id, acted_by, via_grant_id, prev_hash, hash | earning scope: unique (earning_id, event_type, reference); **payee scope: unique (payee_id, event_type, reference)**; hash chain per payee |
| `affiliate_commission` | tenant_id, environment, affiliate_payee_id, order_id, attribution_id, rate_bps, base_minor, amount_minor | unique (order_id) |
| `affiliate_attribution` | tenant_id, affiliate_id, link_id, client_hash, expires_at | HMAC-derived ids only |
| `commerce_refund` | order_id, request_key, stripe_refund_id, amount_minor, kind, status (`claimed|pending|succeeded|failed|canceled`), allocation_status, acted_by, via_grant_id | unique (order_id, request_key); unique (tenant_id, environment, stripe_refund_id) |
| `commerce_refund_allocation` | refund_id, line_id, amount_minor | unique (refund_id, line_id); sum == refund |
| `commerce_dispute` | order_id, stripe_dispute_id, status, is_inquiry, amount_minor, fee_minor, countered_fee_minor, outcome, outcome_seq | unique (tenant_id, environment, stripe_dispute_id) |
| `debt_reservation` | payee_id, debt_event_ids, stripe_transfer_id, status (`claimed|reversing|settled|failed`), version | unique (payee_id, stripe_transfer_id, attempt); §9.7 |
| `payout_batch` | tenant_id, environment, kind, status, total_minor | unique (tenant_id, environment, kind, period_key) |
| `payout_batch_part` | batch_id, part_no, part_count, line_ids, digest (SHA3-256, from the guard), approved_by, step_up_ref, status | unique (batch_id, part_no); ≤ 50 lines and 64 KiB canonical detail |
| `payout_instruction` | batch_id, payee_id, stripe_destination, gross_minor, netted_debt_minor, net_minor, stripe_transfer_id, status (`pending|sending|sent|failed|reconciled`) | unique (batch_id, payee_id); unique stripe_transfer_id |
| `payee_account_lock` | payee_id, version | last lock in I10 |
| `tenant_send_slot` | tenant_id, environment, holder_batch_id, reserved_minor, version | one row per tenant+env; §9.8 |
| `auction_lot` | tenant_id, environment, work_id, artist_payee_id, reserve_minor, buyer_premium_bps_max, start_at, end_at, hard_end_at, status, version | §12 |
| `open_lot` | tenant_id, environment, work_id, lot_id | unique (tenant_id, environment, work_id); created at open, deleted at close — replaces the "partial unique via guard" |
| `auction_bid` | lot_id, bidder_user_id, amount_minor, seq | unique (lot_id, seq) |
| `auction_hold` | bid_id, stripe_payment_intent_id, authorised_minor, capture_before, card_fingerprint_hash, status (`authorizing|held|release_pending|released|captured|expired|failed|reauth_required`) | unique (tenant_id, environment, stripe_payment_intent_id) |
| `commerce_stripe_credential` | tenant_id, environment, purpose, revision, ciphertext, kek_id, key_fingerprint, stripe_account_id, status | unique (tenant_id, environment, purpose, revision); unique (environment, stripe_account_id) non-revoked |
| `commerce_webhook_endpoint`, `commerce_webhook_event` | §8.4-8.5 | §8.5 |
| `commerce_tenant_gate` | tenant_id, gate (GC0-GC5), evidence, recorded_by | unique (tenant_id, gate) |

The party enum and batch shape are declared in full now (`royalty` unused until Phase 7), so later phases
add rows, not columns. Buyer shipping addresses are **not stored**: AZOA stores the Checkout Session id and
reads `shipping_details` from Stripe when a seller needs them (minimisation; no PII retention to design).

### 9.1 Ledger events (one reader)

| event_type | scope | sign | meaning |
|---|---|---|---|
| `accrued` | earning | +net | at `paid` |
| `held`, `released`, `transferred` | earning | 0 | markers; `transferred` names the instruction |
| `reversed` | earning | -x | before payout (`refund`/`chargeback`/`shipping_refund`) |
| `debt` | payee | +x | owed after payout (`refund`/`chargeback`/`dispute_fee`) |
| `debt_settled`, `debt_written_off` | payee | -x | netted from a batch / moved to tenant loss (names debt rows) |
| `reversal_credited`, `debt_credited`, `fee_credited` | earning/payee | +x/-x | undo a named row |
| `commission_*` (`accrued|approved|reversed|restored|paid`) | payee | | `commission_restored` names the reversed row |
| `shipping_recovered` | earning | -x | |

Reader output per payee: `accrued, held, releasable, transferred, clawedBack, reservedDebt, nettableDebt,
payable = max(0, releasable - nettableDebt)` (remainder carried). Property invariants: `clawedBack <=
earning net`; reserved debt counted once; payable never negative; per order, sum of allocations == captured
minus refunds.

### 9.2 Allocation and rounding

Per order, deterministic **largest-remainder** rounding: compute each party's exact share in rational
minor units, floor all, distribute the remaining cents one each to the largest fractional remainders (ties
by `line_no`, then party order), **except** affiliate commission which is always floored and never receives a
remainder; any residual goes to the `platform` party (the tenant). `processor_fee` is a tenant-borne party
recorded from the balance transaction's fee at `paid`; refunds do not return it. Property test over random
small orders: allocation sum == charge, residual only to the tenant, commission never above rate x base.

### 9.3 Refunds

- Created through AZOA (`POST .../orders/{id}/refunds` with line allocation and `request_key`): claim ->
  key `azoa-cx-rf-<refundId>-<token>` -> find-first by PI refunds with `metadata[azoa_refund]`. Refund <=
  captured − refunded, enforced by CAS on `commerce_payment.refunded_minor`. No refund route, store credit
  or manual transfer to a buyer exists (Stripe refunds go to the original method).
- **Refused while the order is disputed** (Stripe forbids refunds outside the dispute process).
- Stripe status `pending` (tenant balance short) keeps the refund `pending`; ledger effects apply at
  `succeeded`; `refund.failed` / `failed` (e.g. `insufficient_funds` after 45 days) marks `failed`, no
  ledger effect, tenant alerted.
- Dashboard refunds: single-seller -> proportional; multi-seller partial without metadata ->
  `needs_allocation` hold incl. shipping and tax lines.
- Effects: before payout -> `reversed`; after payout -> `debt` (nettable, or reserved under §9.7).
  Affiliate commission reduced by the refunded item share.

### 9.4 Disputes and fees

- `charge.dispute.created` with `warning_*` status (inquiry): order flagged, **no** earnings reversal, no
  fee. Reversal is keyed on `charge.dispute.funds_withdrawn` (or a non-warning status on re-fetch).
- At funds withdrawn: order `disputed` and held; unreleased earnings -> `reversed` (`chargeback`); paid
  earnings -> `debt`. The **$15 dispute fee goes to the tenant's loss account** at this point.
- **Sellers own the dispute.** The seller whose goods are disputed is the responsible party: notified at
  once at `created`; supplies evidence (tracking, delivery proof, correspondence) through the tenant within
  `dispute.evidence_deadline_hours`; their allocated part is reversed from earnings while open (above). A
  dispute spanning several sellers is owned per seller for their allocated part. The **tenant remains the
  Stripe account holder that submits** the evidence (AZOA never submits on a seller's behalf directly).
- Countering incurs Stripe's separate countered fee (disputes after 2025-06-17): charged to the tenant's
  loss account when incurred; returned by Stripe on a win -> `fee_credited`.
- `closed` **lost**, for **any** reason (O18): payee-scope `dispute_fee` debts move **both** the received
  and the countered fee from the tenant's loss account to the seller(s) of the disputed lines, by each
  seller's allocation share. Fees sit on the tenant's loss account only while the dispute is open.
- `closed` **won**: `*_credited` rows naming each clawback row + `commission_restored`. The received fee is
  not returned by Stripe and stays with the **tenant** as its own cost; Stripe returns the countered fee.
- **Lost is not terminal:** a later `won` (re-fetch shows status change) applies credits once
  (`outcome_seq` monotone), including crediting a seller `dispute_fee` debt.
- Out-of-order events: re-fetch, apply current state once.

### 9.5 Unrecoverable debt (O8)

Nettable debt older than `debt_writeoff_after_days` with nothing to net -> `debt_written_off` to tenant
loss; payee suspended. Stripe independently collects a negative connected balance from the platform after
180 days (`connect_collection_transfer`); under SC&T a failed reversal does not create a negative connected
balance, so the debt stays in AZOA's ledger.

### 9.6 Fulfilment and release

`shipped` (seller; carrier ref **required** above the new-seller threshold, §6) -> `delivered` **only by
the buyer route or a carrier confirmation**, or auto at `shipped_at + auto_deliver_after_shipment_days`.
Sellers, tenant admins and delegates cannot call the delivered route. `release_at = delivered_at +
hold_after_delivery_days`, and not before the trust tier's first-payout delay.

### 9.7 Debt reservation protocol (replaces Aevani L2)

Aevani held the payout-account row lock across the Stripe reversal call (L2) so a payout run could not net
the same debt. AZOA forbids locks across Stripe calls (I8), so exclusion is a claim:
1. **Claim:** CAS on `payee_account_lock` (version) + create `debt_reservation{claimed}` naming the debt
   rows, in one transaction. Reserved debt leaves `nettableDebt` immediately (I5).
2. **Call Stripe** outside any transaction: find-first reversal on the transfer, else create with key
   `azoa-cx-rv-<reservationId>-<token>`. Reversal succeeds only if the connected account's available
   balance covers it (or connect reserves are enabled); a fully reversed transfer cannot be reversed again.
3. **Settle:** success -> `debt_settled` + reservation `settled` in one transaction (CAS); failure ->
   reservation `failed`, debt returns to nettable.
4. **Batch build and send both re-read reservations** under the payee lock CAS: a payee with a `claimed` or
   `reversing` reservation is skipped-and-carried at build, and refused at send if one appeared after build.
5. A stale `claimed` reservation is resolved by find-first (I2), never by timeout alone.
Flow test: interleave a reversal and a batch send on one payee with a provoked write conflict; debt is
netted or reversed exactly once.

### 9.8 Payout batches

- **Build** (worker, per tenant+env+kind): reader only; ineligible payees (§7.3) and reserved-debt payees
  skipped and carried; affiliates under minimum carried. Instructions frozen at `awaiting_approval`, each
  with `stripe_destination` and `net_minor`.
- **Approval detail (identity-tenancy.md §13.1, verbatim contract):** commerce submits the **full**
  canonical batch part as the step-up `action.detail`, shape `{tenant, environment, batchId, policyVersion,
  lines:[{lineId, payee, destination, net, currency}]}`, `lines` **sorted by `lineId`** (array order is
  significant). Canonical form is **RFC 8785 JCS** (keys sorted by UTF-16 code units, no whitespace, UTF-8);
  digest **SHA3-256**, computed by AZOA's step-up service, never supplied by commerce. Numbers are safe
  integers only (floats rejected); money is integer minor units; any amount that could exceed 2^53−1 is a
  decimal string; undefined fields omitted, `null` kept.
- **Parts:** at most **50 lines and 64 KiB** of canonical detail per approval. The builder splits
  deterministically (lines sorted by `lineId`, chunked in order) into parts `batchId#1/3 ...`, each approved
  separately; an oversize request is refused by the guard with a typed error, never truncated.
- **Approve:** a human holding `finance_approver` in `tenant_membership` at decision time (§10.1) pages
  through the lines on the device and signs; the guard returns the digest, stored on the part.
- **Send:** (a) claim `tenant_send_slot` by CAS (one sending batch per tenant+env; float serialisation); (b)
  a part is held until **its own** approval exists; send re-derives the JCS/SHA3-256 digest from exactly the
  instructions it is about to transfer and refuses on mismatch; re-price is **down only**, and a reduction
  produces a new part needing approval; (c) float: `available.source_types.card − connect_reserved
  − batch_total >= float_reserve_minor` via `GET /v1/balance`; (d) per instruction: CAS
  `payee_account_lock.version` (exclusion), then CAS instruction `pending -> sending`, re-check reservations
  and eligibility, find-first (`transfer_group=cx-po-<batchId>`, `metadata[azoa_instruction]`), create
  transfer with `azoa-cx-po-<instructionId>-<token>`; write `transferred` + `debt_settled` + instruction `sent`
  in one transaction; (e) release the slot. Stripe does not retry failed transfers: a failure marks the
  instruction `failed`, the amount stays payable, the payee is held if the account is restricted.

### 9.9 Timers: workers, not ActionWorkflow

Release, auto-deliver, auction end, hold expiry and re-authorisation deadlines are indexed due-time scans in
hosted workers; every transition is a CAS with I11 retry. ActionWorkflow timers stay for Action graphs.

### 9.10 Integrity reconciler

Daily per tenant: recompute ledger and policy hash chains (I13); compare `transferred` events with Stripe
transfers in each `transfer_group`; compare captured/refunded totals with Stripe. Mismatch freezes batch
build for that tenant (circuit `open`, reason `integrity`) and alerts the node operator.

## 10. Authority: human roles, step-up, delegation seam

### 10.1 Human roles

Fact (identity-tenancy.md §13): tenant human roles are `owner`, `finance_approver`, `member`, held in
identity's `tenant_membership`. **`owner` does not imply `finance_approver`**; a one-person tenant holds both
by explicit assignment. `tenant:provision` API keys (`Helpers/TenantAuthority.cs`) keep provisioning powers
but **an API key can never satisfy a step-up**, so it cannot perform any action in §10.3. Commerce adds only
a `support` role (refunds within cap). Tests: the tenant API key calling approve, activate or credential
change is refused; a human with the required role and step-up succeeds and `acted_by` names the human; an
`owner` without `finance_approver` cannot approve a batch.

### 10.2 Step-up seam

`ICommerceApproval` wraps `IStepUpGuard` (`Services/StepUp`, branch `feat/oidc-provider`, unmerged). A
step-up takes `subjectTenant` + `requiredRole`; the signer must be a human holding that role **at decision
time**. Commerce passes the full canonical action detail (batch part §9.8; policy JSON + hash for
activation; key fingerprint + account id for credential change); the guard computes and returns the
SHA3-256 JCS digest, and the executing step re-derives it. **Conformance test:** the shared C#/TS canonical
test vectors published by the identity session. **Phase 0a** ships `ICommerceApproval` with a test-only
implementation that applies the same JCS/SHA3-256 canonicalisation (passing the shared vectors) and requires a
second human principal's confirmation; live switches cannot be turned on while it is registered (startup
check). Phase 0b swaps in `IStepUpGuard` once merged.

### 10.3 Never-alone actions

Need step-up by a human of the tenant itself holding the required role, whoever initiated (tenant staff or
delegate). Rule: **money approvals** (payout batch approval, a refund above a delegate's cap) need
`finance_approver`; **configuration and trust changes** (policy activation, money switches and launch gates,
Stripe credentials and webhook endpoints, payee add and payout-account change, partner hosts, grant and cap
changes, capability enablement) need `owner`.

| Action | `actionKind` | `requiredRole` |
|---|---|---|
| Approve a payout batch part (signs the full canonical detail) | `payout.batch.approve` | `finance_approver` |
| Change a payee's payout account or mint an Account Link for an existing payee | `commerce.payee_account.change` | `owner` |
| Register, rotate or revoke Stripe credentials or webhook endpoints | `commerce.stripe_credential.change` | `owner` |
| Add a payee; change a payee's identity status or an affiliate's attribution link | `commerce.payee.change` | `owner` |
| Activate a policy version; flip a money switch or launch gate | `commerce.policy.activate` | `owner` |
| Enable a capability | `commerce.capability.enable` | `owner` |
| Register or change partner hosts / return URLs | `commerce.partner_host.change` | `owner` |
| Change a delegation grant or a delegate's refund cap | `commerce.refund_cap.change` | `owner` |
| Refund above the cap, or any refund when the cap is unset | `commerce.refund.over_cap` | `finance_approver` |

`delegation.grant.change` (issuing, widening or re-capping a grant) is **never delegatable**: only the
tenant's own principal can do it.

### 10.4 Delegate limits (seam in 0a, enforced in 0b)

Grant schema: canonical in the managed-tenant-delegation track spec §5 (AZOA PR #19); this track consumes it
and defines no grant fields of its own. Owner decisions from that track, binding here: the node is operated by
an entity separate from OverseasGenAI — the named node operator is **Escherbridge**; in v1 a managing tenant may run **only ordinary payments and refunds
to client-approved payees**; caps apply per approved workflow and per client grant (the lower wins), plus a
**node-set daily ceiling per manager tenant** that neither the manager nor the client can raise.


- Grant tenant must equal route tenant and the loaded resource's `tenant_id`; re-checked in the service
  layer.
- Every draft or job records `via_grant_id`; execution re-checks the grant; revocation cancels pending
  drafts; system workers never inherit delegate authority.
- O14 refund cap is **cumulative per grant per rolling window (policy, default 7 days) and per order**; a
  delegate may not refund alone an order whose earnings are already `transferred`; refunds where buyer,
  seller or affiliate are linked to the delegate's principals are flagged.
- **AI-agent principals** get their own grant class: read + draft only; no refund-alone, no fulfilment marks.
  Approval screens show the structured diff, never agent-written text.
- Delegates see identity **status** only, never KYB documents or owner PII.

## 11. Public API and SDK

Hosted Stripe Checkout (SAQ A). Holds return a PaymentIntent `client_secret` for 3DS, which needs Stripe.js
on the partner host (SAQ A-EP-adjacent for that host; stated as a partner-host constraint); the
`client_secret` is never logged. AZOA never receives card numbers.

Acting principal and tenant are separate inputs, authorised as a pair through `ICommerceActingAuthority`;
every ledger-affecting command writes `acted_by`, `acting_for_tenant_id`, `via_grant_id`, `request_key`.

Routes (OIDC bearer; tenant never a body field; no cookie-authenticated commerce routes):
- `POST /api/commerce/orders` (product refs + qty; prices from `commerce_catalog_item`) -> order +
  `request_key` (bound to a body hash).
- `POST .../orders/{id}/checkout` -> `{ url, expiresAt }`; `success_url`/`cancel_url` must be an **exact
  origin** in `commerce_partner_host` (https only, no wildcard, no userinfo, no fragment). This is **not**
  the signed-link `returnUrl` rule (`AccessLinkMintingService.cs:290-310` accepts any http(s) URL).
- On `checkout.session.completed`: look the session up by the id stored on the payment row, assert
  `amount_total`, `currency`, `livemode` and account equal the frozen order; mismatch -> not `paid`, alert row.
- Orders read; seller `POST .../lines/{id}/ship`; buyer-only `POST .../lines/{id}/delivered`.
- Tenant admin: catalog, policy versions, partner hosts, roles, refunds, refund allocation, payout batches,
  payee onboarding (link delivered to payee), dispute evidence.
- Glitxz: lots, bids (returns hold `client_secret`), second-chance accept.
- SDK `sdk/azoa-wallet/src/commerce/`; amounts `Number.isSafeInteger && > 0`.

## 12. Glitxz auctions (single bidders)

### 12.1 Lots
Open creates `open_lot` (claim row; one open lot per work) and `auction_lot{open}`. Soft close: a bid inside
`soft_close_window` of `end_at` extends `end_at` by `extension`, never past `hard_end_at` (`start_at +
max_lot_hours + max_total_extension`). No bids / reserve not met -> `unsold`. Close deletes `open_lot`.
Clock: soft close uses node time (UTC, NTP-synced; skew alarm > 2 s); hold validity uses Stripe's
`capture_before` only, with a fixed safety margin of 6 h.

### 12.2 Holds
- Each new leading bid authorises a hold for **bid × (1 + max buyer premium bps)** (3DS via client secret)
  **before** the bid is accepted; capture never exceeds `authorised_minor` (no overcapture, no incremental
  authorisation).
- **Losing holds are released at outbid and at hammer** (claim `release_pending`, idempotent cancel). Only
  the leader ever holds funds. Cap: one live hold per bidder per lot; at most `max_live_holds_per_bidder`
  per tenant (default 3).
- Winner: capture `amount_to_capture` = hammer + premium with key `azoa-cx-cap-<holdId>-<token>`; Stripe
  Tax calculation attached at capture (§16).
- `charge.expired` / PI `canceled` on re-fetch -> hold `expired`; if it was the leader before hammer, see §12.4.

### 12.3 Second-chance offer (O9, single winner)
Capture failure -> lot `capture_failed` -> offer to the runner-up (next-highest distinct bidder): the
runner-up is asked for a **fresh authorisation** at their own bid (+ premium) within `offer_window_hours`
(default 24); accept = authorise then capture immediately, so no hold has to survive the window. Decline,
timeout or failure -> next bidder, up to `max_offers` (default 2); then `unsold`. Shill-related bidders
(§12.6) are skipped.

### 12.4 Hold validity and re-authorisation (state machine)
Default lot length: **`max_lot_hours = 96`** and `max_total_extension = 6 h`, so a hold placed at open is
still inside 4d18h minus the 6 h margin at the hard end. For tenants that set longer lots (allowed up to
the 7-day CIT window only with an explicit policy flag), the state machine has a `reauth_required` step:
when `capture_before − margin < hard_end_at`, the leader is asked to re-authorise (a **new PaymentIntent**;
Stripe does not extend validity); the old hold is cancelled after the new one is `held`. Not done by
`capture_before − margin` -> the bid is void, the hold released, and leadership passes to the next bidder,
who must authorise fresh (as §12.3). A lot may never be configured such that `hard_end_at` exceeds the
leader's `capture_before` without passing through `reauth_required`.

### 12.5 POD and royalties
POD orders take the goods path with an artist + platform split (O13: no owner share computed). The
`royalty` party exists in the enum; Glitxz-only resale royalty allocation lands in Phase 7.

### 12.6 Shill bids
Refused: bids from the artist payee's subject, the tenant's role holders and delegates, and their linked
principals. Flagged: the same hashed `card.fingerprint` across bidders on one lot. Buyers are not KYC'd, so
this is **detection, not prevention**; collusion through unrelated accounts and cards is not detectable here.

## 13. Migration

- **Aevani:** no live orders; Aevani's checkout/ledger is switched off once Phases 1-5 are done; sellers and
  affiliates re-onboarded as controller-property accounts of Aevani's Stripe account.
- **Glitxz (live holds):** per-lot cutover; legacy lots finish on the legacy path; AZOA ignores PIs with no
  `auction_hold` row; optional adopt by find-first per owner choice. Glitxz's legacy endpoint stays (counts
  toward the 16-endpoint cap). Memberships stay on Glitxz until their follow-on track.

## 14. Identity

AZOA OIDC (other session). Identomat: sellers KYB at approval; affiliates KYC at first payout (O12); AML only
via `KycAmlStreams.Effective`. Stripe's own verification does not satisfy independent KYC obligations, so
Identomat stays. Buyers are not KYC'd.

## 15. Two rails and launch gates

Unit rail (`Providers/Fiat/**`, `Services/Fiat/**`, `/api/fiat/*`) and goods rail (`Services/Commerce/**`,
`/api/commerce/*`) share only `Providers/Stripe/**` (§3.2). Architecture test: commerce references neither
`Providers/Fiat/**`, `Services/Fiat/**`, `IValueRailProvider`, custody nor reserve types; the unit rail
never references `Services/Commerce`; node-wide `FiatOptions` keys are not resolvable from commerce.

Goods launch gates (per tenant, before `live` money; GC0, GC3 and GC5 recorded by the node operator):
- **GC0 Third-party operation (unverified legal question).** "Confirm with Stripe support and counsel
  before GC-live" that a third party (AZOA) may operate a tenant's Stripe account, including Connect
  transfers to the tenant's connected accounts, with tenant-created restricted keys. Stripe's Services
  Agreement allows use by the user's "authorized representatives" and documents restricted keys for third
  parties, but nothing found permits or forbids this for Connect money movement. **Fallback if the answer is
  no:** AZOA becomes a **Stripe App** installed by each tenant (OAuth 2.0, Accounts v1), with the same key
  split expressed as App permissions; if Apps may not create Connect transfers, the tenant's own finance user
  sends each approved batch from AZOA's digest through an App-hosted confirm action, and AZOA reconciles by
  find-first. Credentials, ledger and webhooks are unchanged in either fallback. Counsel also confirms the
  14-days-after-delivery hold is a precondition-based hold Stripe accepts.
- **GC1** live onboarding + money keys registered, account pinned and KYB-matched, both endpoints verified
  with a signed test event.
- **GC2** money switches explicitly on; float reserve set; policy reviewed; trust tier set.
- **GC3** every phase's `/security-review` PASS; live drill done.
- **GC4** payee KYB/KYC, AML, `transfers` capability and cooling-off gates failing closed in tests.
- **GC5** regulatory sign-offs (§17) recorded.

## 16. Tax

AZOA records a `tax` line from Stripe Tax on the tenant's account: `automatic_tax` on Checkout (with
`liability[type]=self`); for manual-capture auction PaymentIntents the **Tax Calculation API**, attached via
`hooks[inputs][tax][calculation]` at capture. Stripe does **not** adjust the tax transaction to the captured
amount and does **not** create tax reversals for disputes; Stripe Tax ignores connected-account data. These
are **tenant duties** (on the onboarding checklist, owner-acknowledged at GC5): reconcile auction tax to the
hammer amount, record dispute tax reversals, maintain registrations, product tax codes and
marketplace-facilitator status. Tax never enters a payee balance; tax refunds are carried by the tenant.
Unverified: Stripe Tax behaviour on Checkout partial refunds (Phase 1 test-mode check).

## 17. Regulatory flags (flags, not advice)

- Money transmission: funds stay in the tenant's Stripe account; AZOA directs payouts — counsel confirms
  AZOA's role (with GC0).
- Marketplace facilitator tax: tenant obligation.
- Securities: POD owner share and group ownership records are follow-on tracks gated on counsel.
- 1099-K/1099-NEC via Stripe Connect tax reporting: tenant checklist.

## 18. Out of scope and follow-on tracks

Out of scope: managed fractional custody; non-USD; ownership trading; tax computation; invoices for
clawback; embedded Checkout; buyer KYC; extended/incremental authorisation and overcapture.

Follow-on tracks (each its own track; trigger to open it):

| Track | Contents | Trigger |
|---|---|---|
| `commerce-group-bids` | group bids, per-member holds and step-up, 24 h cover window (O9 group part) | single-bidder auctions live on Glitxz for 30 days |
| `commerce-notary-record` | signed ownership record: canonical bytes with domain `azoa:notary:v1`, key id, `prev_hash` chain, periodic head anchoring, explicit supersession records with reason, written only after capture, public verify endpoint | securities counsel opinion received |
| `commerce-pod-owner-share` | O13 owner-share switch | counsel sign-off + notary track done |
| `commerce-memberships` | Billing subscriptions on the tenant account, entitlement events | Glitxz asks to move memberships |
| `commerce-delegated-admin` | delegation beyond the §10 seam: grant issuance UX, agency console requirements (short-lived, single-tenant, sender-constrained tokens), egress allowlist if any tenant URL is ever fetched | delegation track (`azoa-delegation-plan`) lands its grant model |

## 19. Review findings not adopted

Sources: `.omc/research/sweep-{critic,security,stripe}.md` (untracked). Every other finding is fixed in the
text above.

| Finding | Not adopted because |
|---|---|
| Critic C1 option (a): keep leader + runner-up holds | Owner direction chose fresh re-authorisation (§12.3); two holds double 3DS friction and lock honest bidders' funds (security E3). |
| Critic M2: cut self-serve onboarding from the track | O7 is an owner decision; it moves to Phase 0b instead of out. |
| Critic: narrower alternative (AZOA as services, products keep ledgers) | O1 stands; recorded beside D56 as considered and not chosen. |
| Security G4: webhook rate limit "likely one shared bucket" behind Railway | Partly wrong: `Program.cs:2019` calls `UseForwardedHeaders`; whether Railway's proxy is trusted is config, not verified. Moot: commerce partitions by `endpointId` (§8.5). |
| Security A1: automated match of `GET /v1/account` profile to KYB entity | Fuzzy match would be unreliable; adopted as an operator check at GC1 instead. |
| Security H2: field-level encryption of buyer addresses | Superseded by not storing addresses at all (§9). |
| Security D6: DPoP/mTLS sender-constrained delegate tokens | Belongs to the OIDC/delegation sessions; listed in `commerce-delegated-admin`. |
| Security requirement 9 alternative: dedicated restricted DB user for commerce | Hash chain + reconciler chosen (I13); a second runtime user is a deployment change across the node, out of this track. |
| Security B1: "held in a KMS" | Railway has no KMS; sealed-variable KEK behind `IKeyWrapper` chosen for v1 with stated residual risk and a trigger for cloud KMS (§8.1). |
| Stripe: Accounts v2 + thin events | v1 accounts with controller properties keep the OAuth/App fallback (GC0) open. |
| Stripe: `balance_settings...minimum_balance_by_currency` to hold the float | Unverified for a platform's own account; float protected by `tenant_send_slot` + reserve + manual payout schedule recommendation. |
| Critic H5 "clock drift: node vs Stripe time" as a skew budget | Adopted differently: soft close is node-time only, hold validity Stripe-time only with a fixed margin (§12.1); no cross-clock comparison remains. |
