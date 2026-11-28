---
type: spec
track_id: marketplace-commerce_20261128
title: "Marketplace commerce: card checkout, order splits, refunds, disputes and payouts for tenant stores"
status: pending
supersedes_decision: D45
decision: D56
---

# Track Specification: Marketplace commerce

## 1. Goal

AZOA takes card payments for goods for its tenant products, splits each order between sellers/artists,
the platform (the tenant) and affiliates/owners, handles refunds and disputes, and pays out. First two
tenants: **Aevani** (multi-seller goods store) and **Glitxz** (timed art auctions, memberships,
print-on-demand).

This reverses **D45** ("the AZOA rail is the fiat<->platform-unit on/off-ramp, not project checkout";
`docs/FIAT-RAIL.md` "What is NOT yet built", last bullet). The reversal is recorded as **D56** in
`conductor/RUNBOOK.md` §3. D43 (AZOA owns the Stripe rail, no sidecar) and D44 (token-native; fiat is
only on/off-ramp *for units*) still bind: this track adds a second, separate **goods rail**; it does not
make fiat a unit rail.

## 2. Owner decisions encoded (2026-11-28)

| # | Decision | Where it lands in this spec |
|---|---|---|
| O1 | AZOA runs commerce for both products, checkout included; supersedes D45 | §1, D56 |
| O2 | Each tenant keeps its **own** Stripe account as merchant of record (MoR); AZOA acts on it with tenant-scoped restricted keys and tenant-scoped webhook endpoints | §5, §7 |
| O3 | Aevani money policy, all as tenant configuration | §6 |
| O4 | Glitxz: soft-close timed auctions, card holds, group bids, notary ownership record, POD owner share (counsel first), Glitxz-only resale royalties, memberships | §10, §11 |
| O5 | Sign-in via AZOA OIDC (other session); one KYC/KYB/AML provider per node (Identomat) | §12 |
| O6 | Return URLs only for registered partner hosts | §9 |
| O8 (2026-11-28, answers) | Unrecoverable seller debt: tenant absorbs after N days (default 180, tenant-configurable) and the seller is suspended | §8.3a |
| O9 | Auction capture failure: group members have 24 h to cover a shortfall; otherwise, and for single winners, a second-chance offer to the next bidder with a live hold | §10.2, §10.4 |
| O10 | Dispute fee: tenant carries it, except the seller carries it when the dispute is lost for non-delivery | §8.3 |
| O11 | Tax v1: Stripe Tax `automatic_tax` on the tenant's own Stripe account for all tenants; tenant-supplied amounts out of v1 | §14 |
| O12 | Aevani affiliates are identity-verified (KYC) at first payout | §6, §12 |
| O13 | POD owner share before counsel: not computed at all; print sales split artist + platform only; no owner liability accrues; owner-share computation is a later counsel-gated switch per tenant | §10.6 |
| O14 | Delegate refunds: alone only up to a per-grant cap set by the client tenant; above it the client's step-up is required; cap unset = never alone | §16 |
| O7 (2026-11-28, later) | Commerce tenants are provisioned dynamically (OverseasGenAI clients become business tenants after KYB, self-serve); a tenant may be administered by another tenant under a delegation grant designed elsewhere | §6a, §16 |

## 3. Grounding: what exists today

| Exists | Path | Reused how |
|---|---|---|
| Node-wide Stripe credentials `StripeCredentials(ApiBaseUrl, SecretKey, Timeout)` resolved from `FiatOptions.ForEnvironment` | `Providers/Fiat/StripeGateway.cs:12`, `Controllers/StripeWebhookController.cs:65-66` | The HTTP adapter is reused; the **credential source** is new (per tenant). Node-wide keys are never used for commerce. |
| Creation fence: claim row -> version-CAS fence -> claim-bound idempotency key `<prefix><rowId>-<token>` -> attach; 23 h replay window | `Providers/Fiat/AGENTS.md` §creation-fence, `Providers/Fiat/FiatHostedCreation.cs` | Every commerce Stripe create uses the same pattern. |
| Connect transfers with `transfer_group`, list-by-group for find-first | `Providers/Fiat/StripeConnectGateway.cs:305-378` | Seller/affiliate transfers; find-first before create. |
| Transfer reversal | `Providers/Fiat/StripeTransferReversal.cs`, `StripeConnectGateway.cs:208` | Clawback of an unpaid-out transfer (debt reservation). |
| Refund gateway with list-by-PI | `Providers/Fiat/IStripeRefundGateway.cs`, `StripeGateway.cs:214-229` | Refund find-first. |
| Signed webhook inbox, signature-is-the-only-auth, body never an authority, 5xx when unverifiable | `Controllers/StripeWebhookController.cs`, `Services/Fiat/StripeWebhookInbox.cs`, `FiatEventDispatcher.cs`, `FiatEventRecovery.cs` | Pattern copied into a tenant-scoped commerce inbox; the unit-rail endpoint is untouched. |
| Connected-account onboarding with claim metadata `azoa_payout_claim` | `Services/Fiat/OffRamp/PayoutAccountService.cs` | Seller/affiliate payout accounts are created **on the tenant's account** with the same fence. |
| Tenant-funded payout ledger and float | `Services/Fiat/OffRamp/TenantPayoutFunding.cs`, `TenantPayoutLedger.cs`, `Persistence/SurrealDb/Models/TenantPayoutFloat.cs` | Not reused for goods (units-only). Float check for goods reads the tenant's Stripe available balance. |
| Reversal saga three-rung ladder | `Services/Fiat/Reversal/**`, `FiatCompensationSaga` | Unit-rail only; goods disputes get their own ledger events (§8). |
| Invoices are bookkeeping; `PayInvoiceAsync` only CAS-flips `Open -> Paid` | `Services/Commercial/CommercialPrimitivesService.cs:511-548` | Unchanged. Commerce orders are not invoices; `receipt_view`/`statement_view` access links can later render commerce receipts. |
| Secret envelopes bound to tenant+registration+revision | `Services/Webhooks/WebhookSecretProtector.cs` (`WalletKeyService.EncryptSecretEnvelope`) | Same construction for Stripe restricted keys and webhook signing secrets. |
| Durable workflow timers (`WorkflowAdvance.Timer`, `AwaitingTimer`) | `Services/Actions/Workflow/WorkflowAdvancement.cs:30-50` | **Not used** for commerce timers (§8.6). |
| AML read only through `KycAmlStreams.Effective(lineage)` | `Services/Kyc/KycScreeningSources.cs:162` | Payout eligibility reads AML only through it. |
| SDK money surface, request keys | `sdk/azoa-wallet/src/money/{commercial,request-key,flows}.ts` | New `commerce` module beside it (§9). |

Reference implementation whose invariants are requirements here: Aevani store
`plantcommerce/plantapp/src/lib/server` (`AGENTS.md` §Seller ledger vocabulary, §Refunds on multi-seller
orders, §Lock order, §Payout flow tests; `services/{order,checkoutPayment,sellerEarningLedger,sellerLedgerBalance,payoutJobs,payoutExecution,refundCore,refundAllocation,refundClawback}.ts`).
Glitxz today: `frontend-starters/glitxz/apps/web/src/lib/stripe.ts` creates `capture_method: 'manual'`
PaymentIntents with `transfer_group: auction_<id>`, captures with `amount_to_capture`, cancels, and
transfers to the artist (separate charges and transfers).

## 4. Carried-over invariants (requirements, not suggestions)

- **I1 Claim before send.** A durable `pending` row exists, committed, before any Stripe create. Its id
  derives the Stripe idempotency key (`azoa-cx-<kind>-<rowId>`), so a retry can never mint a second key.
- **I2 Find-first reconciliation.** A pending row older than `StaleClaim` (default 10 min) or older than
  the 23 h replay window is reconciled at Stripe (by `transfer_group` + `metadata[azoa_row]`, PI id, or
  refund list) **before** any create. A Stripe object found is adopted even past the key window.
- **I3 One reader.** Every balance (earning, held, releasable, clawed back, reserved debt, nettable debt,
  affiliate payable) comes from `ICommerceBalanceReader`. An architecture test forbids aggregating
  `commerce_ledger_event` anywhere else.
- **I4 Explicit event types.** Credits never reuse a debit type with a flipped sign and always name the
  row they undo (`credits_event_id`).
- **I5 Reserved vs nettable debt.** Debt waiting on a Stripe transfer reversal is *reserved*: counted once
  in `clawedBack`, never nettable while active. Only `nettableDebt` is subtracted from a batch.
- **I6 Money switches off by default.** Each switch (charge, capture, transfer, refund-API, payout batch,
  affiliate accrual, owner share) is a separate setting; an absent setting is off; an unset number
  (rate, window, minimum, reserve) means **no money moves** and the path refuses, never defaults.
- **I7 Idempotency keys derive from ledger row ids**, never from request bodies or clocks.
- **I8 No DB transaction spans a Stripe call** (transaction-scope rule 5 in `Providers/Fiat/AGENTS.md`).
- **I9 Body is never an authority.** Webhook payloads are triggers; every amount is re-read from Stripe.
- **I10 Lock order** (adapted from Aevani): `commerce_order` -> `commerce_earning` -> `affiliate_commission`
  -> `payee_account`. Implemented as version CAS on those rows in that order; no path reaches upward.

## 5. Payment model and charge-type decision

**Decision: separate charges and transfers (SC&T) on the tenant's own Stripe account for every split
case.** Payments are charged on the tenant platform account (tenant = MoR); sellers, artists, owners and
affiliates are Express/Custom connected accounts **of the tenant's platform**; AZOA creates transfers
later from ledger instructions.

Why, against Stripe's actual semantics ([Connect charge types](https://docs.stripe.com/connect/charges),
[SC&T](https://docs.stripe.com/connect/separate-charges-and-transfers),
[create transfer](https://docs.stripe.com/api/transfers/create)):

| Option | Semantics | Fit |
|---|---|---|
| Direct charge on the seller's connected account | Seller's account is the MoR; fees/refunds/disputes land on the seller | Contradicts O2 (tenant is MoR) and "store carries tax refunds". Rejected. |
| Destination charge (`transfer_data.destination`, `application_fee_amount`) | One destination per charge; funds move to it as part of the charge | Cannot split one order across several sellers + an affiliate; cannot hold 14 days after delivery; cannot net debt into a later batch. Rejected. |
| **SC&T** | Charge on the platform; any number of transfers later, linked by `transfer_group`; `source_transaction` ties a transfer to one charge's funds | Multi-seller, delayed release, batch netting, affiliate payouts and clawback all fit. **Chosen.** |

Per case:
- **Aevani goods order:** hosted Checkout Session (`mode=payment`, automatic capture) on the tenant
  account, `payment_intent_data.transfer_group = cx-order-<orderId>`. Payouts are **batched per payee**
  across many orders, so batch transfers do **not** use `source_transaction` (one transfer spans many
  charges) and draw from the tenant's available balance -> the float check (§8.5) is mandatory, and the
  tenant platform account's automatic payout schedule must leave the float (Stripe warns automatic
  payouts can empty the balance transfers rely on; tenant onboarding checklist item).
- **Glitxz auction:** PaymentIntent with `capture_method=manual` on the tenant account per leading bid
  ([place a hold](https://docs.stripe.com/payments/place-a-hold-on-a-payment-method)); capture the
  winner's hold; artist/owner transfers later via SC&T. Matches the live Glitxz design, so migration is
  adoption, not re-platforming.
- **Glitxz print-on-demand:** same as an Aevani order (artist = seller; owners via the owner-share split).
- **Glitxz memberships:** Stripe Billing subscription on the tenant account, no split, no connected
  account. AZOA records the subscription and invoice events for entitlement only (Phase 8).

Hold validity: card authorisations are typically valid ~7 days online (Visa customer-initiated 7 days,
Visa merchant-initiated ~5 days; [capture later](https://docs.stripe.com/payments/place-a-hold-on-a-payment-method));
the authority is the charge's `capture_before` field. Extended authorisation (up to 30 days) is
MCC-dependent ([extended authorization](https://docs.stripe.com/payments/extended-authorization)). See §10.3.

## 6. Tenant policy: configuration and versioning

`commerce_policy` (SurrealDB, SCHEMAFULL) — **immutable rows**; unique index `(tenant_id, version)`.
A change writes a new version; `commerce_tenant.active_policy_version` points at it (CAS). Every order pins
`policy_version` + `policy_hash` (SHA-256 of the canonical JSON) at creation, and every computed split is
frozen into `commerce_allocation` rows at payment time, so **a policy change never rewrites past orders**;
refunds/disputes of an old order use its pinned version.

Policy fields (Aevani values shown; every unset value disables the dependent money path per I6):

| Field | Aevani | Notes |
|---|---|---|
| `platform_fee_bps` + `platform_fee_base` | 800, `item_price` | fee on item price only |
| `shipping_to` | `seller_full` | shipping passes to the seller who ships |
| `shipping_refund_recovery` | `from_receiving_seller` | refunded shipping is clawed from that seller |
| `tax_in_seller_balance` | `false` (fixed) | tax never enters any payee balance; tax refunds carried by the tenant |
| `hold_after_delivery_days` | 14 | earning releasable at delivered_at + 14 d |
| `auto_deliver_after_shipment_days` | 14 | shipped -> delivered if no carrier confirmation |
| `affiliate.rate_bps`, `affiliate.base` | 250, `item_price` | |
| `affiliate.attribution_days` | 60 | unset = no attribution |
| `affiliate.exclude_self_purchase`, `exclude_own_products` | true, true | |
| `affiliate.restore_on_dispute_won` | true | needs `commission_restored` credit event (Aevani lacked it) |
| `clawback_after_payout` | `net_later_batches` | never invoiced |
| `payout.affiliate_minimum_minor` | 5000 (USD) | |
| `payout.approval_threshold_minor` | 0 | every batch needs approval |
| `payout.step_up_required` | true | `IStepUpGuard` (§8.5) |
| `payout.float_reserve_minor` | unset until the owner sets it | unset = no batch sends |
| `identity.affiliate` / `identity.seller` | `kyc_at_first_payout` / `kyb_at_approval` | |

Policy write route is tenant-admin only, audited, and itself a security-reviewed path.

## 6a. N tenants, onboarded self-serve

Aevani and Glitxz are the first two tenants, not a fixed pair. Everything per tenant is **data, not
deployment**: a commerce tenant is a `commerce_tenant` row created by a self-serve onboarding flow that
requires the tenant's KYB to be approved (Identomat) first. Credentials (§7), webhook endpoints (§7),
policy (§6), partner hosts (§9), money switches and launch-gate evidence (§13) are all rows keyed by
`tenant_id`. **No per-tenant env variable, appsettings key or deploy** exists anywhere in this design; node
config holds only node-wide limits (e.g. max tenants, the global commerce kill switch). Product-specific
behaviour (auctions, POD, memberships) is enabled per tenant by `commerce_tenant.capabilities`, not by
product name, so a new OverseasGenAI client tenant can switch on any subset. Gate state is per tenant
(`commerce_tenant_gate` rows GC1-GC5 with evidence + who recorded it); one tenant going live never moves
another. The architecture test also forbids tenant ids or product names as literals in `Services/Commerce`.

## 7. Per-tenant Stripe credentials and webhook routing

**Storage.** `commerce_stripe_credential` (SCHEMAFULL): `tenant_id`, `environment` (`test|live`),
`revision`, `restricted_key_ciphertext`, `key_fingerprint` (last 4 + SHA-256 prefix), `stripe_account_id`
(read back from `GET /v1/account` at registration and pinned), `status` (`active|retiring|revoked`),
`created_at`, `retire_after`. Unique `(tenant_id, environment, revision)`; at most two non-revoked
revisions per `(tenant_id, environment)`. Ciphertext via a `StripeCredentialProtector` built exactly like
`WebhookSecretProtector` (envelope bound to purpose `azoa:commerce:stripe-rk:1`, tenant, revision) so a
ciphertext copied to another tenant row fails to decrypt.

**Restricted key scope** ([API keys](https://docs.stripe.com/keys)): write on Checkout Sessions,
PaymentIntents, Refunds, Transfers, Transfer Reversals, Accounts/Account Links (connected), Disputes
(evidence); read on Balance, Charges, Events, Payouts. No Billing write until Phase 8. Registration
validates the key by calling read-only endpoints and refuses a `sk_` full secret key.

**Rotation.** Register revision N+1 -> verify -> mark N `retiring` with `retire_after` -> resolver prefers
the newest `active` -> after the window N is `revoked` and its ciphertext wiped. In-flight claims keep
working because idempotency keys do not depend on the API key (Stripe keys are scoped per account).

**Never logged.** The resolver returns a `TenantStripeCredentials` whose `ToString()` is redacted; a test
drives every commerce path with a sentinel key and asserts the sentinel never reaches logs, problem
details, audit rows or exceptions.

**Webhooks** ([webhooks](https://docs.stripe.com/webhooks), [Connect webhooks](https://docs.stripe.com/connect/webhooks)).
Each tenant gets two endpoints on its own Stripe account: account events and Connect (connected-account)
events, both at `POST /api/commerce/webhooks/stripe/{endpointId}`. `endpointId` is an opaque id mapping to
one `commerce_webhook_endpoint` row (`tenant_id`, `environment`, `kind`, signing-secret ciphertext,
previous secret + expiry during Stripe's secret roll). Routing rules:
1. Unknown `endpointId` -> 404; known but secret unconfigured -> 500 (keep Stripe retrying, as
   `StripeWebhookController.cs:68-77` does).
2. Verify the signature with **that endpoint's** secret only — never iterate all tenants' secrets.
3. `livemode` must equal the endpoint's environment; `event.account` (Connect) must be a payee account
   registered under the same tenant; otherwise record `rejected_cross_tenant` and 2xx (do not retry).
4. Inbox row `commerce_webhook_event` unique on `(tenant_id, stripe_event_id)`; duplicate = 2xx no-op.
5. **Ordering is never assumed.** Handlers re-fetch the object (PI, charge, refund, dispute, transfer,
   payout) with the tenant key and act on its current state; state transitions are monotone CAS so a late
   older event is a no-op.
6. **Replay.** Operator route `POST /api/admin/commerce/webhook-events/{id}/replay` re-dispatches a stored
   event; a reconciler also lists `GET /v1/events` since the last cursor per tenant to catch missed
   deliveries (find-first, never create from an event).

The unit-rail endpoint `/api/fiat/webhook/stripe` and its node-wide secret are untouched.

## 8. Data model (SurrealDB tables, SCHEMAFULL, all amounts `long` minor units + `currency`, USD only per D13/D15)

| Table | Key fields | Uniqueness / guarantee |
|---|---|---|
| `commerce_tenant` | tenant_id, product (`aevani|glitxz`), active_policy_version, money switches snapshot | unique tenant_id |
| `commerce_policy` | tenant_id, version, json, hash | unique (tenant_id, version); immutable (no UPDATE permission) |
| `commerce_payee` | tenant_id, kind (`seller|artist|owner|affiliate`), subject_user_id, stripe_account_id, identity_status | unique (tenant_id, kind, subject_user_id); unique (tenant_id, stripe_account_id) |
| `commerce_order` | tenant_id, buyer_user_id, request_key, policy_version, policy_hash, status (`draft|awaiting_payment|paid|partially_refunded|refunded|disputed|closed`), currency, totals | unique (tenant_id, request_key) |
| `commerce_order_line` | order_id, kind (`item|shipping|tax|discount`), payee_id, product_ref, qty, unit_minor, amount_minor, fulfillment (`pending|shipped|delivered`), shipped_at, delivered_at | unique (order_id, line_no) |
| `commerce_payment` | order_id, stripe_checkout_session_id, stripe_payment_intent_id, stripe_charge_id, amount_minor, status, creation fence fields | unique order_id (one live payment per order); unique (tenant_id, stripe_payment_intent_id) |
| `commerce_allocation` | order_id, line_id, party (`payee|platform|affiliate|tax`), payee_id, amount_minor | unique (line_id, party, payee_id); written once at `paid`; sum == charge amount (asserted) |
| `commerce_earning` | tenant_id, payee_id, order_id, line_id (or `shipping`), net_minor, release_at, status | unique (line_id, payee_id) |
| `commerce_ledger_event` | earning_id or payee_id, event_type, amount_minor, reason, reference, credits_event_id | unique (earning_id, event_type, reference); append-only |
| `affiliate_commission` | tenant_id, affiliate_payee_id, order_id, attribution_id, rate_bps, base_minor, amount_minor, policy_version | unique (order_id) (one affiliate per order) |
| `affiliate_attribution` | tenant_id, affiliate_id, link_id, client_hash, expires_at | HMAC-derived ids only, no raw IP/UA (Aevani rule) |
| `commerce_refund` | order_id, request_key, stripe_refund_id, amount_minor, kind (`full|partial`), allocation_status (`auto|needs_allocation|allocated`) | unique (order_id, request_key); unique (tenant_id, stripe_refund_id) |
| `commerce_refund_allocation` | refund_id, line_id, amount_minor | unique (refund_id, line_id); sum == refund amount |
| `commerce_dispute` | order_id, stripe_dispute_id, status, amount_minor, fee_minor, outcome | unique (tenant_id, stripe_dispute_id) |
| `payout_batch` | tenant_id, kind (`seller|affiliate`), status (`draft|awaiting_approval|approved|sending|sent|partially_failed|cancelled`), total_minor, approved_by, step_up_ref, float_snapshot | unique (tenant_id, kind, period_key) |
| `payout_instruction` | batch_id, payee_id, gross_minor, netted_debt_minor, net_minor, stripe_transfer_id, status (`pending|sending|sent|failed|reconciled`) | unique (batch_id, payee_id); unique stripe_transfer_id; idempotency key `azoa-cx-po-<instructionId>` |
| `payee_account_lock` | payee_id, version | the I10 last lock; payout claim and debt settlement CAS here |
| `notary_ownership_record` | tenant_id, work_id, seq, owners[{subject, bps}], prev_hash, hash, signature (node identity key), recorded_by | unique (work_id, seq); append-only; bps sum 10000; hash chain |
| `auction_lot` | tenant_id, work_id, artist_payee_id, reserve_minor, start_at, end_at, soft_close_window, extension, status (`scheduled|open|closing|sold|unsold|capture_failed`), version | unique (tenant_id, work_id, status=open) via guard |
| `auction_bid` | lot_id, bidder (user or group_id), amount_minor, placed_at, seq | unique (lot_id, seq); monotone amount enforced by lot CAS |
| `auction_hold` | bid_id, member_user_id, share_minor, stripe_payment_intent_id, capture_before, status (`authorizing|held|released|captured|expired|failed`), origin (`azoa|adopted`) | unique (tenant_id, stripe_payment_intent_id); unique (bid_id, member_user_id) |
| `auction_group` | lot_id, members[{user, share_bps}], shipping_address_ref, status | unique (lot_id, group_key) |
| `commerce_stripe_credential`, `commerce_webhook_endpoint`, `commerce_webhook_event` | §7 | §7 |

### 8.1 Earning ledger events (one reader)

Carried from Aevani with two additions (`commission_restored`, `shipping_recovered`):

| event_type | sign | meaning |
|---|---|---|
| `accrued` | +net | earning at `paid` (item net of platform fee, plus shipping if policy says) |
| `held`, `released`, `transferred` | 0 | lifecycle markers (`released` at release_at; `transferred` names the instruction) |
| `reversed` | -x | reduction before payout (reason `refund`/`chargeback`/`shipping_refund`) |
| `debt` | +x/-x | owed by payee after payout: `refund`/`chargeback` (reserved while a transfer reversal is pending), `dispute_fee`, `debt_released`, `debt_restored`, `debt_settled` (-x, netted from a batch) |
| `reversal_credited` / `debt_credited` / `fee_credited` | +x / -x / -x | undo a named row (dispute won) |
| affiliate: `commission_accrued`, `commission_approved`, `commission_reversed`, `commission_restored`, `commission_paid` | | `commission_restored` names the `commission_reversed` row it undoes (owner rule: restored if dispute won) |

`ICommerceBalanceReader` returns per payee: `accrued, held, releasable, transferred, clawedBack,
reservedDebt, nettableDebt, payable = releasable - nettableDebt` (floored at 0, remainder carried).
Property invariants (tested): `clawedBack <= earning net`; reserved debt counted once; never negative
payable; sum over all parties of allocations == captured charge minus refunds, with tenant absorbing tax
and unrecovered amounts.

### 8.2 Refunds (incl. multi-seller partial)

- Refunds are created **through AZOA** (`POST /api/commerce/orders/{id}/refunds` with line allocation
  and `request_key`), so AZOA knows lines at creation; claim row -> key `azoa-cx-rf-<refundId>` ->
  find-first by listing PI refunds with `metadata[azoa_refund]`.
- Refunds made in the Stripe Dashboard arrive as `charge.refunded`/`refund.created`; single-seller orders
  allocate proportionally (items, then shipping, tax per policy); **multi-seller partial refunds without
  AZOA metadata become `needs_allocation`** and put an order hold that blocks release, transfers and
  commission approval until a tenant admin allocates (Aevani PR #57 rule), now **including shipping and
  tax lines** (closes Aevani's open gap: shipping allocates to the seller who received it; tax allocates to
  the tenant).
- Effects: before payout -> `reversed`; after payout -> `debt` (reserved if AZOA tries a transfer
  reversal first, else nettable per `clawback_after_payout = net_later_batches`). Affiliate commission is
  reduced by the item-share refunded (`commission_reversed`).

### 8.3 Disputes

`charge.dispute.created` -> order `disputed`, hold the order; earnings not yet released -> `reversed`
(reason `chargeback`); already paid -> `debt`; dispute fee -> `dispute_fee` debt on the seller(s) per
allocation share per policy `dispute_fee_bearer = tenant_except_non_delivery_loss` (O10): the tenant carries
the fee, except a dispute **lost** with reason `product_not_received` puts a `dispute_fee` debt on the
seller(s) of the disputed lines.
`charge.dispute.closed` won -> `*_credited` rows naming each clawback row + `commission_restored`;
lost -> hold lifted, debts stand. Out-of-order (`closed` before `created`) is handled by re-fetching the
dispute and applying the terminal state once.

### 8.3a Unrecoverable debt (O8)

Nettable debt older than `debt_writeoff_after_days` (policy; default 180) with no payable balance to net
is written off: a `debt_written_off` event (-x, names the debt rows) moves it to the tenant's loss, and the
payee is suspended (`commerce_payee.status = suspended`: no new listings, sales or payouts). A later
earning of a reinstated payee does not resurrect written-off debt.

### 8.4 Fulfilment and release timers

`shipped` (seller marks, carrier ref optional) -> `delivered` (carrier/buyer confirm, or auto at
shipped_at + `auto_deliver_after_shipment_days`) -> `release_at = delivered_at + hold_after_delivery_days`.

### 8.5 Payout batches

Batch build (worker, per tenant, per kind) reads `ICommerceBalanceReader` only; affiliates under minimum
carry forward. Status `awaiting_approval`. Approval: tenant admin calls approve -> `IStepUpGuard`
(provided by the other session) with `{subject, actionKind: "payout.batch.approve", amount: total,
resourceType: "payout_batch", resourceId: batchId}`; refused/expired step-up = no state change.
**Send** (separate step): re-read balances (re-price down only, never up), float check `stripe
available_balance(currency) - batch_total >= float_reserve_minor` via `GET /v1/balance` with the tenant
key; then per instruction: CAS `pending -> sending` on `payee_account_lock`, find-first
(`transfer_group=cx-po-<batchId>` + `metadata[azoa_instruction]`), create transfer with key
`azoa-cx-po-<instructionId>`, write `transferred` + `debt_settled` in one DB transaction. A crash between
create and write is recovered by the find-first on the next pass. Payee eligibility at send: identity
status (KYB approved / KYC approved) and AML `KycAmlStreams.Effective(lineage) == NO_HIT`; ineligible
payees are skipped and carried, never sent.

### 8.6 Timers: workers, not ActionWorkflow

Release, auto-deliver, auction end and hold expiry are system invariants, not tenant-authored Action
graphs, so they run as indexed due-time scans (`release_at`, `auto_deliver_at`, `end_at`,
`capture_before`) in hosted workers like `Services/Fiat/OffRamp/BankPayoutReconciliationWorker.cs`. Every
transition is a CAS, so two workers or a restart cannot double-apply. ActionWorkflow timers
(`WorkflowAdvance.Timer`) stay for Action graphs; a tenant Action may *read* commerce state later.

## 9. Public API and SDK surface

Storefront flow uses **hosted Stripe Checkout first** (no card data or Stripe.js in the storefront, PCI
SAQ A, reuses the creation fence and `expires_at` pin). Embedded Checkout (`ui_mode=embedded`) is a later
option behind the same API (Phase 5) once partner-host CSP is designed.

**Acting principal and tenant are separate inputs.** Every command resolves `actor` (the authenticated
principal: user, tenant service client, or a delegate tenant's principal) and `tenant` (the tenant acted
for, from the route `/api/commerce/tenants/{tenantId}/...` for admin routes, or from the storefront
client's registration for buyer routes) independently, then authorises the pair: own-tenant role, or a
delegation grant (designed elsewhere; consumed through one `ICommerceActingAuthority` seam). Every
ledger-affecting command writes `acted_by` (principal id + kind), `acting_for_tenant_id`, `via_grant_id`
(null when not delegated) and `request_key` onto the command's durable row and every
`commerce_ledger_event` it produces, so "who acted, for which tenant" is answerable from the ledger alone.

Routes (OIDC bearer from AZOA's provider; tenant never a body field):
- `POST /api/commerce/orders` (cart: product refs + qty; prices come from the tenant catalog adapter,
  never from the client) -> order + `request_key`.
- `POST /api/commerce/orders/{id}/checkout` -> `{ url, expiresAt }`; `success_url`/`cancel_url` must
  match a registered partner host (`commerce_partner_host` per tenant; same rule as
  `Fiat:Checkout:AllowedReturnOrigins` and the signed-link `returnUrl` binding).
- `GET /api/commerce/orders/{id}`, `GET /api/commerce/orders` (buyer), seller: `POST .../lines/{id}/ship`,
  buyer: `POST .../lines/{id}/delivered`.
- Tenant admin: policy versions, partner hosts, refunds, refund allocation, payout batches
  (list/approve/send), payee onboarding links, dispute evidence upload.
- Glitxz: `POST /api/commerce/lots`, `POST /api/commerce/lots/{id}/bids` (returns hold `client_secret`
  for 3DS), group bid routes, `GET /api/commerce/works/{id}/ownership`.
- SDK: `sdk/azoa-wallet/src/commerce/` (`createOrder`, `startCheckout`, `getOrder`, `placeBid`,
  `approveGroupShare`, seller and admin clients), request keys via the existing `money/request-key.ts`,
  refusals via `money/refusal.ts` codes.

## 10. Glitxz specifics

### 10.1 Auctions
Soft close: a bid within `soft_close_window` of `end_at` extends `end_at` by `extension` (lot CAS). No
bids at end -> `unsold`; relist is a new lot by the artist. Reserve not met -> `unsold`, holds released.

### 10.2 Holds
Only the **current leading bid** holds a card. New leading bid -> new hold authorised (3DS via client
secret) **before** the bid is accepted; then the previous leader's hold is cancelled (claim row
`release_pending` first; cancel is idempotent). Winner: capture `amount_to_capture` = hammer price (+
buyer premium per policy) with key `azoa-cx-cap-<holdId>`. Capture failure (O9) -> `capture_failed`; a single
winner's lot goes straight to a **second-chance offer**: the next-highest bid whose hold is still `held` is
offered the lot at its own bid (offer window per policy, default 48 h; accept = capture). Losing bids' holds
are therefore released only after capture succeeds or the offer chain ends; with no eligible bid the lot ends
`unsold`.

### 10.3 Hold validity vs lot length
A hold must be capturable at `end_at` + capture grace. If `capture_before < end_at + grace` (soft close can
push past it), the leader is asked to re-authorise; if not done before end, the bid is void and the next
valid bid with a live hold wins. Lot duration is capped by policy (`max_lot_days`, default 6).

### 10.4 Group bids
`auction_group` members each authorise their share (`share_bps`) with their own hold and a step-up
(`actionKind: "auction.group.share.approve"`); a group bid is placeable only when every member's hold is
`held`; one shipping address chosen at group creation. Win captures each member's hold; any member
failure (O9) opens a 24 h cover window: the other members may authorise holds for the shortfall
(each with a step-up); if fully covered, capture proceeds and the notary record uses the adjusted shares;
otherwise the group's win fails and the second-chance offer of §10.2 runs.

### 10.5 Notary ownership record
`notary_ownership_record` is append-only, hash-chained per work, signed with the node identity key
(`Services/Conformance/ProtectedFileNodeIdentityKeyService.cs`), percentages in bps summing to 10000.
An auction win by a group writes the new owners with their shares. It is a **record**, not custody:
managed fractional custody is deferred.

### 10.6 POD owner share and royalties
POD split per work: artist majority, owners and platform minor (numbers per work, not final). **The
owner revenue share is a securities flag: no owner-share money is computed or paid until counsel signs off**
(O13: until then the owner share is **not computed at all** — print sales split artist + platform only and
no liability to owners accrues; `owner_share.enabled` is a later per-tenant switch, off, flipped only with
counsel sign-off recorded). Resale royalties apply only to resales on Glitxz (a later lot of
the same work credits the artist a `royalty` allocation per policy).

## 11. Migration

- **Aevani:** no live orders. Aevani's checkout/ledger code is switched off and replaced by AZOA calls;
  sellers and affiliates are (re)onboarded as connected accounts of Aevani's Stripe account. No data
  migration beyond catalog references.
- **Glitxz (live holds exist today, must not break):** per-lot cutover. Lots that opened before cutover
  finish on the legacy Glitxz path; AZOA never touches their PIs (webhook handler ignores PIs with no
  `auction_hold` row). New lots are created in AZOA. Optionally an import adopts an open legacy lot by
  find-first on its PIs (`origin=adopted`) only when the owner chooses it per lot. Glitxz's existing
  webhook endpoint stays; AZOA's endpoints are added beside it. Memberships move last (Phase 8).

## 12. Identity

Sign-in through AZOA OIDC (other session; this track consumes the bearer). Identomat is the node's only
KYC/KYB/AML provider: sellers KYB-approved at seller approval; affiliates KYC at first payout (O12; Aevani and the default for new tenants); AML only via
`KycAmlStreams.Effective(lineage)`. Buyers are not KYC'd.

## 13. Two rails, kept apart, and launch gates for goods

The **unit rail** (`Providers/Fiat/**`, `Services/Fiat/{OnRamp,OffRamp,Reversal}`, `/api/fiat/*`) mints and
redeems platform units and is gated by Blockchain mode, platform-token genesis, custody D27/D36 and price
schedules. The **goods rail** (`Services/Commerce/**`, `/api/commerce/*`) never mints, holds, transfers or
redeems units, never touches custody or reserve partitions, and uses tenant credentials only.

Enforced by an architecture test: no type in `Services/Commerce` references `IValueRailProvider`,
`OnRamp*`, `OffRamp*`, `TenantPayoutFloat`, custody or reserve types; no unit-rail type references
`Services/Commerce`; node-wide `FiatOptions` keys are not resolvable from commerce. So unit gates neither
block goods nor can be bypassed through goods (a goods payment can never produce a unit).

Goods launch gates (all required per tenant before `live` money):
- **GC1** tenant live restricted key registered, account id pinned, both webhook endpoints verified with a
  signed test event.
- **GC2** each money switch explicitly on for `live`; float reserve set; policy version reviewed by owner.
- **GC3** every phase's `/security-review` PASS recorded; Stripe live drill (§Phase 9) done by the owner.
- **GC4** payees: KYB/KYC + AML gates wired and failing closed in tests.
- **GC5** regulatory sign-offs below recorded as owner decisions (not legal advice from this track).

## 14. Tax

Out of scope: computing tax, nexus, filing, remittance, marketplace-facilitator registration. AZOA records
a `tax` line whose amount comes from Stripe Tax on the tenant's own Stripe account (`automatic_tax` on the
Checkout Session; O11); tenant-supplied amounts are out of v1. Tax never enters a payee balance; tax refunds are carried by the tenant. The tenant must
supply: tax registrations, product tax codes, and whether it is a marketplace facilitator in each state.

## 15. Regulatory flags (flags, not advice)

- **Money transmission:** funds stay in the tenant's Stripe account and move to payees via Stripe; AZOA
  never holds funds. AZOA still *directs* payouts for tenants — counsel to confirm AZOA's role as a
  technology provider in each relevant state.
- **Marketplace facilitator tax:** Aevani and Glitxz likely are marketplace facilitators; obligations sit
  with the tenant.
- **Securities:** recorded-owner share of POD proceeds may be an investment contract; no owner-share money
  moves before securities counsel (§10.6). Group ownership records likewise.
- **Affiliate/seller tax reporting (1099-K/1099-NEC):** tenant responsibility via Stripe Connect tax
  reporting; flagged for the tenant onboarding checklist.

## 16. Delegated administration

Delegation itself (grant model, issuance, revocation, scoping) is designed elsewhere; this track only
consumes it. A delegate (e.g. OverseasGenAI administering a client tenant) may create and manage the
tenant's commerce workflows — catalog references, orders, fulfilment marks, refund allocation, building payout batches, drafting policy versions — always recorded with
`via_grant_id`. A delegate may **never do these alone**; each needs a step-up approval by a principal of
the tenant itself (`IStepUpGuard` with the tenant's own subject), whatever the grant says:

| Action | `actionKind` |
|---|---|
| Change a payee's payout account (connected account / bank) | `commerce.payee_account.change` |
| Register, rotate or revoke the tenant's Stripe credentials or webhook endpoints | `commerce.stripe_credential.change` |
| Approve a payout batch | `payout.batch.approve` |
| Add a payee (seller, artist, owner, affiliate) | `commerce.payee.add` |
| Activate a policy version or flip a money switch / launch gate | `commerce.policy.activate` |
| Refund above the grant's refund cap, or any refund when the cap is unset (O14) | `commerce.refund.over_cap` |

Refunds (O14): a delegate may refund alone only while the refund amount is within `refund_cap_minor` on its
grant, set by the client tenant; the cap is read from the grant at command time and recorded on the refund
row. Unset cap = no refund alone.

A delegate's draft of any of these is stored as `awaiting_tenant_approval` and expires; nothing moves money
until the tenant approves. Tests: delegate alone is refused on each row above; delegate + tenant step-up
succeeds and records both principals.

## 17. Out of scope (see also `plan.md` §What is deliberately not in this track)
Managed fractional custody; non-USD; secondary-market trading of ownership shares; tax computation;
invoices for clawback; embedded Checkout in Phase 0; buyer KYC.
