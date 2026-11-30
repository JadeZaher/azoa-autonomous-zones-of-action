---
type: Module Notes
title: Providers/Fiat — Stripe rail adapters
tags: [fiat, stripe, hosted-session, creation-fence, D1, request-void, stripe-session-verdict]
---

# Providers/Fiat

Stripe checkout (`FiatRailProvider`, `StripeGateway`) and Stripe Connect (`StripeConnectGateway`)
adapters. The gateway files now live in `Providers/Stripe/` (see its `AGENTS.md`); this file keeps their invariants. Domain rules for money in/out live in `Services/Fiat/**/AGENTS.md`; this file covers the
adapter-level invariants.

## §creation-fence — one Stripe object per hosted claim (D1, round 4)

Both Stripe-backed hosted flows — checkout (`FiatRailProvider.BeginCheckoutAsync`) and the
payout account (`PayoutAccountService.BeginSetupAsync`) — ride `hosted_session` and share
`FiatHostedCreation`:

1. **Claim** with a fresh `CreationToken`. `ClaimAdmissionAsync` is create-if-absent on
   `(flow, provider, admission key)`, so every concurrent request ends up holding the *same* row.
2. **Adopt the row's token**, never the request's. The token is a durable property of the claim
   incarnation, not a secret of the request that wrote it (the same rule `HostedIdentityRecovery`
   uses). Exclusivity comes from step 3, not from who knows the token.
3. **Fence before the external call.** `TryBeginCreationAsync` is a version CAS that sets
   `creation_started_at` only while it is `NONE`; exactly one caller wins. A loser re-reads.
4. **Send with a claim-bound Stripe idempotency key** `<prefix><rowId>-<creationToken>`
   (`FiatHostedCreation.IdempotencyKey`). Any request that finds the fence already begun —
   a concurrent loser or a retry after a crash/lost response — *replays the same key*, so Stripe
   returns the object it already created (or answers a concurrent duplicate with a 409, which is
   surfaced as busy). Two different keys for one claim are impossible.
5. **Attach with the token** (`TryAttachProviderSessionAsync`: version CAS + `CLAIMED` + token +
   begun creation + no provider id). The loser of the attach race re-reads and accepts the row only
   if it carries the very Stripe id its own create returned.

**Why it is crash-safe.** Every crash point leaves a row the next request resolves without a second
Stripe object: before step 3 → the next caller begins the fence; between 3 and 5 → the next caller
replays the same key and attaches; after 5 → the row is attached and is reused. No DB transaction
spans the Stripe call (transaction-scope rule 5).

**The replay window.** Stripe prunes idempotency keys after at least 24 hours, so a replay later
than that could open a second object. `FiatHostedCreation.ReplayWindow` is 23 hours measured from
`creation_started_at` (which precedes the first send, so the window is conservative). Past it, or on
a quarantined row, the verdict is `NeedsOperator`. The generic operator route
(`POST /api/operator/hosted-sessions/{id}/reconcile`) cannot resolve Stripe rows (it needs a provider-attempt
record the fiat path never writes), so payout-account setups have their own Stripe-specific exit:
`POST /api/admin/fiat-payouts/accounts/{userId}/setup/resolve` (`PayoutAccountService.ResolveStuckSetupAsync`,
see `Services/Fiat/OffRamp/AGENTS.md` §account-recovery). Connected accounts carry
`metadata[azoa_payout_claim]=<rowId>` and `metadata[azoa_user_id]` so that exit can find the one Stripe opened.
Checkout claims have no operator exit: a new request key opens a new claim, and a Stripe session a lost response
created expires unpaid (RV-L1-01). The key holder's own exit is the request-key void (§request-void), which
abandons an unattached claim at any age — past the replay window and quarantined included.

## §expiry-pin — checkout `expires_at` is fixed per claim (D8, round 4)

Stripe answers `idempotency_error` when a key is replayed with different parameters, so a replay
after a lost create response must send the exact bytes of the first attempt. `expires_at` is
therefore `creation_started_at + clamp(SessionExpiryMinutes, 35, 1440)`
(`FiatRailProvider.PinnedCheckoutExpiry`): `creation_started_at` is written once by the creation
fence, so every replay of one claim computes the same instant. The 35-minute floor is Stripe's
30-minute minimum plus a replay margin. Once the pinned expiry is closer than 31 minutes, the
claim can no longer be (re)sent validly — if the first create never reached Stripe, Stripe would
reject the short lifetime — so the node answers "This payment page has expired. Start a new
payment." (Conflict) instead of looping on a create Stripe refuses. A new request key opens a new
claim; a Stripe session the lost response did create simply expires unpaid (nobody holds its URL).

**Close before answering (LOW-1, final gate).** `INTENT_EXPIRED` is key-releasing, so that answer may
not be a read. An earlier send of the same claim can still be mid-create — fenced at T0, its Stripe
create landed, its attach stalled past the floor — and an attach at the unchanged version would hand
out a payable page for a key the client has just released. `CloseLapsedClaimAsync` therefore runs the
void's abandon CAS (`TryAbandonAsync`, the same write as §request-void) on the fenced `CLAIMED` row
first, and answers `INTENT_EXPIRED` only when it wins; the stalled attach then fails its CAS and takes
begin's existing expire-the-orphan path (`REQUEST_VOIDED`, page expired at Stripe). If the abandon
loses, the row is re-read and decided: voided → `REQUEST_VOIDED`; terminal → `INTENT_FINISHED`; a page
attached (the stalled attach won) → `ResumeAttachedAsync(claimLapsed: true)`, i.e. expire it at Stripe
and decide with the single classifier (§stripe-session-verdict) whatever the clock says; unattached
but not `CLAIMED` → `INTENT_NEEDS_REVIEW`; still an unattached claim at a new version → retry (bounded,
then `RAIL_BUSY`). The winning answer's `result` is the claim as the abandon found it (`starting`, no
page), which is the "never started" proof clients key on; a later GET reads the same row `expired`, and
a later resend gets `REQUEST_VOIDED`.

## §webhook-secrets — platform and Connect endpoints (F-M2, round 4)

Stripe signs connected-account events (`payout.*`, `account.*` with an `account` field) on a
**Connect** webhook endpoint whose signing secret differs from the platform endpoint's. Configure
`Fiat:<Env>:WebhookSecret` (platform endpoint, required) and `Fiat:<Env>:ConnectWebhookSecret`
(Connect endpoint, optional). `StripeWebhookController` verifies with the platform secret first,
then the Connect secret. With a **distinct** Connect secret configured, each secret is accepted
only for its own endpoint's events — a Connect-signed event must carry `account`, a
platform-signed one must not — so a leaked secret of one endpoint cannot forge the other's events.
With no Connect secret (or the same value, as `stripe listen --forward-connect-to` uses in dev) the
single platform secret verifies both. Register both endpoints in the Stripe dashboard: the platform
endpoint for `checkout.session.*`, `charge.*`, `transfer.*`; the Connect endpoint for `payout.*` and
`account.updated`. Both URLs are `POST /api/fiat/webhook/stripe`.

## §same-key-replay-codes — telling one 409 from another

A persisted idempotency key gets resent after a lost answer, and `BeginCheckoutAsync` (and the
cash-out claim in `Services/Fiat/OffRamp/OffRampService.cs`) answers several different situations
with the same HTTP 409 — a caller that only reads the status cannot tell "finished, start fresh"
from "still in flight, keep waiting" from "wrong account". Each situation now carries a stable
`code` on the existing `AZOAResult` envelope (`FiatConsumerErrors`), with the HTTP status and human
message unchanged so this is additive for any caller that still only reads those:

- `REQUEST_KEY_IN_USE` — a different account's `OwnedBy`/`DrivenBy` check failed on this key.
- `INTENT_FINISHED` — `HostedSessionStates.IsTerminal` on the claimed row; nothing left to resume.
- `INTENT_EXPIRED` — see the proof rule below; nothing else may emit it.
- `INTENT_NEEDS_REVIEW` — `FiatCreationVerdict.NeedsOperator` on begin: the 23-hour replay window
  elapsed, or the row is quarantined, with no provider session ever attached. (The void closes such a
  claim instead; §request-void.)
- `REQUEST_VOIDED` — the key was voided (§request-void); nothing was or can be paid under it.

These five strings are a wire contract with the SDK (`sdk/azoa-wallet`) and the ArdaNova BFF; never
rename or repurpose them once shipped. Every controller switch that can see one maps it to 409
(`FiatCheckoutController.Start`, `TenantPayoutBalanceController.TopUp`), never to the 400 default.

**The proof rule.** Four codes are KEY-RELEASING — `REQUEST_KEY_IN_USE`, `INTENT_FINISHED`,
`INTENT_EXPIRED`, `REQUEST_VOIDED`: clients release the request key and unlock the form. So one of
them may be sent only when the code path that emits it can PROVE the key's outcome is settled —
nothing was or can be paid under it, or (`INTENT_FINISHED`) the intent is terminal and its `result`
says exactly what was paid. `INTENT_NEEDS_REVIEW` is final for the begin (stop resending) but NOT
key-releasing: begin cannot prove the lost create never reached Stripe, so nothing proves the key
dead; the client keeps the key and shows the intent named in `result`. Its exit is the void, which
CAN close that claim — a page never attached can never be handed out — and answers `voided`
(§request-void). Anything the node cannot prove gets a non-final answer — a
200 projection, a 503, or the generic 409 `CONFLICT` — because a key-releasing code on a payment that
is clearing is a double charge (the person pays again on a fresh key). The full same-key resend
contract for checkout begin (`FiatRailProvider.BeginCheckoutAsync`; the SDK emulator mirrors this table):

| situation (key already admitted) | answer |
|---|---|
| page attached, open and inside its lifetime | 200, resumed, `paymentUrl` set |
| Stripe says the session is `complete` (paid OR unpaid), or the intent is `AwaitingOutcome` / `Resuming` | 200, resumed, the projection, `paymentUrl: null` |
| the Stripe re-read fails | 503 `DEPENDENCY_UNAVAILABLE` (§settlement-read-failure) |
| intent terminal | 409 `INTENT_FINISHED`, `result` = the projection (503 if that projection's Stripe read fails) |
| page attached + past expiry, intent `AwaitingSubject`, fresh read `expired` unpaid | 409 `INTENT_EXPIRED`, `result` = the projection |
| page attached + past expiry, intent `AwaitingSubject`, fresh read still `open` | expire it AT STRIPE first (§stripe-session-verdict), then: `expired` → 409 `INTENT_EXPIRED`; `complete`/`paid` → 200 projection, `paymentUrl: null`; expire failed and the re-read still `open`, unknown status, or unreadable → 503 `DEPENDENCY_UNAVAILABLE` |
| no page ever attached and the pinned expiry is inside the 31-minute floor (§expiry-pin) | the void's abandon CAS first; won → 409 `INTENT_EXPIRED` (nothing was or can be payable), `result` = the claim's projection as the abandon found it (`starting`); lost to a stalled attach → that page is settled at Stripe as in the row above |
| needs operator | 409 `INTENT_NEEDS_REVIEW` (not key-releasing), `result` = the projection |
| key voided (tombstone or voided intent), including a void that won the race against this begin | 409 `REQUEST_VOIDED`, `result: null` |
| key bound to another account | 409 `REQUEST_KEY_IN_USE`, `result: null` (never the other account's intent) |
| Stripe answers 409 / `idempotency_key_in_use` (a same-key request still in flight) | 409 `CONFLICT` (`FiatConsumerErrors.RequestInFlight`) — keep the key, retry |

**409 `result`.** `INTENT_FINISHED`, `INTENT_EXPIRED` and `INTENT_NEEDS_REVIEW` carry, in the
envelope's `result`, exactly the `FiatCheckoutIntent` projection `GET /api/fiat/checkout/{userId}/{intentId}`
returns (`intentId`, `status`, `settlementState`, `paymentUrl: null`, `amountPaidMinorUnits`, ...), so a
client that lost its first answer can tell a `complete`/`payment_received` intent from a failed one.
`code`, HTTP status and `message` are unchanged; the field is additive (`FiatRailProvider.FinalConflict`).
The void route answers 409 `INTENT_NEEDS_REVIEW` only for an unattached row that is no longer `CLAIMED`
(a shape no begin produces); its body carries `{outcome:"revealed", intentId, intent}` — never
`voided`. `REQUEST_VOIDED` and `REQUEST_KEY_IN_USE` stay `result: null`.

Where it lives: the `FiatCreationVerdict.Attached` branch calls `ResumeAttachedAsync`, which re-reads
Stripe BEFORE deciding and, for a past-expiry `AwaitingSubject` page, settles it with
`SettleCheckoutSessionAsync` — the same expire-first classifier the void uses. The fence's verdict
alone is not proof — it only says a Stripe session exists, which is exactly when something may have
been paid. `ProjectAsync` hands back `paymentUrl` only while the intent is `awaiting_payment` and
Stripe reads `open`.

**A fresh `complete` outranks the row (LOW-3).** `ProjectAsync` reports `processing` whenever a fresh
Stripe read says `complete` (paid OR unpaid), whatever the row says — including `expired`, which
clients read as settled-and-unpaid and release the key on. Two row words survive it, because each
already records how that page ended: `complete` (the webhook saw it paid; `settlementState` says
whether the funds landed) and `failed` on an unpaid page (`checkout.session.async_payment_failed`
leaves Stripe at exactly `complete` + `unpaid`, so overriding it would park a failed bank debit at
`processing` forever). A `failed` row Stripe reads as paid contradicts itself and reads `processing`.

`StripeGateway.SendAsync` maps every Stripe 409 (and the `idempotency_key_in_use`
code) to the non-final `CONFLICT`, never to `RAIL_REFUSED`/400, which clients treat as final.

## §stripe-session-verdict — one classifier for "can anything still be paid on this page?"

`FiatRailProvider.SessionVerdict.cs` holds the only code that turns a Stripe Checkout read into a
key decision: `JudgeCheckoutSession` (`paid` or `complete` → `PaidOrClearing`; `expired` → `Dead`;
`open` → `Payable`; else `Unknown`) and `SettleCheckoutSessionAsync`, which never returns `Payable`:
an `open` page is expired at Stripe (`POST /v1/checkout/sessions/{id}/expire`, Idempotency-Key
`FiatCheckoutVoid.ExpireIdempotencyKey(intent, session)`), and a refused, lost or inconclusive expire
is settled by a fresh read — `expired` → `Dead`, `complete`/`paid` → `PaidOrClearing`, anything else
(still `open`, unknown, unreadable) → `Unknown`. Both the void (§request-void) and the same-key resume
call it, so "voided" and "INTENT_EXPIRED" cannot mean different things again.

**Why the resume may not trust a clock.** The row's `ExpiresAt` IS Stripe's `expires_at`, stored at
attach, so "our page is past expiry and Stripe's own `expires_at` has passed too" was one fact read
twice. Stripe keeps a session `open` past `expires_at` while its PaymentIntent is still confirming
(a payer in 3DS or a slow confirm), and the node's clock can run ahead of Stripe's. An earlier version
answered `INTENT_EXPIRED` on `open` + clock: the client released the key and Stripe completed the
payment seconds later. Expiring at Stripe turns the clock into a question only Stripe can answer.
Because the void and the resume share the expire key, a void after a resume's expire replays the same
request (and a resume after a void's expire reads `expired`), never a second expire.

## §request-void — the one authoritative way to discard a request key

**Why it exists.** Clients (the SDK, the ArdaNova BFF) persist the request key and resend it after a
lost answer; the key is the lock against a second payment. A client cannot safely discard a key on
its own ("start a new payment", "cancel", a first answer lost before any intent id came back):
only the node knows whether anything was admitted under it, and a late in-flight begin could still
be admitted after a client-side discard. `POST /api/fiat/checkout/{userId}/requests/{requestKey}/void`
(`FiatCheckoutController.VoidRequest` → `FiatRailProvider.VoidRequestAsync`, in
`FiatRailProvider.Void.cs`) is that server call. The proof rule above governs it: it answers
`voided` only when it can prove nothing was or can be paid under the key.

**Same gates and key as begin.** `AuthoriseSubjectAsync` (first-party self, or an API-key tenant with
`tenant:provision` and live consent) and `BuildAdmissionKey` (`{subject}:{tenant|self}:{key}`) are the
very methods `Start` uses. No KYC/KYB gate: voiding moves no value, and a lapsed approval must not
stop a person from cancelling. A route value containing `%2F` is refused 400: routing leaves an
encoded `/` undecoded, so it would name a different key than begin stored and a "voided" would lie.

**How it serializes with begin.** There is no lock; the fence is the admission row plus its
state-version CAS — the same one begin already relies on.
1. The void's admission candidate IS a tombstone (`ABANDONED`, `authoritative_outcome=VOIDED`,
   `outcome_detail=VOIDED_BEFORE_ADMISSION`). `ClaimAdmissionAsync` is create-if-absent on the unique
   `(flow, provider, admission key)`, so a void and a begin racing on an unclaimed key resolve to one
   row: if the void created it, every later begin finds a voided row.
2. Every begin step that can lead to a page URL leaving the node — the creation fence
   (`TryBeginCreationAsync`) and the attach (`TryAttachProviderSessionAsync`) — is a CAS requiring
   `CLAIMED` at the observed version. The void's only write on an admitted row is
   `TryTransitionAsync(→ ABANDONED, VOIDED, VOIDED_AFTER_ADMISSION)` at the version it read. Exactly
   one lands; the loser re-reads. A void that loses re-decides on the new row (bounded attempts, then
   503 `RAIL_BUSY`). Begin's lapsed-claim path (§expiry-pin) makes the very same write before it answers
   `INTENT_EXPIRED`.
3. Begin checks `FiatCheckoutVoid.IsVoided` after the claim, after the fence verdict, and after a lost
   attach. In the last case its Stripe create already ran; the page was never handed out (a URL leaves
   only after a won attach), and begin expires it at Stripe best-effort.

**Decision table** (`TryVoidAdmittedAsync`; answers are the wire contract the SDK and BFF build on):

| state under the admission key | effect | answer |
|---|---|---|
| nothing admitted | tombstone written | 200 `{outcome:"voided", intentId:null}` |
| already voided (tombstone / voided intent) | none | the same 200 as the first void (idempotent) |
| `CLAIMED`, no page attached — any age: replayable, past the replay window, quarantined or tokenless | CAS → `ABANDONED`/`VOIDED` | 200 `{outcome:"voided", intentId}` |
| `CLAIMED`, no page attached, and a late attach wins the version race | the void re-reads and decides the attached row below | as for that row |
| page attached, fresh Stripe read `expired` | CAS → `ABANDONED`/`VOIDED` | 200 voided |
| page attached, fresh Stripe read `open` | expire at Stripe, then CAS → `ABANDONED`/`VOIDED` | 200 voided |
| expire refused or lost, and a fresh read then says `complete`/`paid` | none | 200 `{outcome:"revealed", intentId, intent}` |
| Stripe says `complete` (paid OR unpaid) or `paid` | none | 200 revealed |
| intent `AWAITING_OUTCOME`, `RESUMING`, or terminal (not voided) | none | 200 revealed |
| Stripe unreadable; expire failed and the re-read still says `open`; unknown status | none | 503 `DEPENDENCY_UNAVAILABLE` |
| no page attached and the row is not `CLAIMED` (a shape no begin produces) | none | 409 `INTENT_NEEDS_REVIEW`, `result: {outcome:"revealed", intentId, intent}` |
| key bound to another account | none | 409 `REQUEST_KEY_IN_USE` |

`intent` on `revealed` is exactly the projection `GET /api/fiat/checkout/{userId}/{intentId}` returns.

**Why an unattached claim is voidable at any age (M2).** A page URL leaves the node only after a won
attach, and the attach (`TryAttachProviderSessionAsync`, both stores) requires `State == CLAIMED` —
even on a quarantined row, where it otherwise skips the caller's version so a late original response
can resolve the quarantine. The abandon CAS takes `CLAIMED` away, so after it no page can be attached
and no URL can leave; a page Stripe may hold for the claim (a lost create response) is one nobody was
or can be handed, and it lapses unpaid at its pinned `expires_at` (§expiry-pin). If the attach wins
instead, the abandon loses its version CAS and the void re-decides the now-attached row with the single
classifier (expire at Stripe, then void or reveal), so it never answers `voided` while a handed-out
page is payable. The replay window and quarantine stay on BEGIN only: begin's job is to hand out a
page, and past the window (or under quarantine) it cannot replay the create without risking a second
Stripe object, nor prove the first one never landed — so it answers `INTENT_NEEDS_REVIEW`. The void
needs neither proof because it hands nothing out. Before this, both begin and void answered 409 for
such a claim, and the operator route (`HostedSessionReconciliationController`) refuses rows without a
KYC attempt, so the key — and the person's device — was trapped forever.

**Stripe expire.** `POST /v1/checkout/sessions/{id}/expire` with Idempotency-Key
`azoa-fiat-checkout-expire-<intentId>-<stripeSessionId>` (`FiatCheckoutVoid.ExpireIdempotencyKey`),
fixed per intent so a retried void replays the same request rather than issuing a second one, and a
void that finds the row already voided never calls Stripe. Any failed or inconclusive expire is
settled by a fresh read, never assumed: `expired` → void, `complete`/`paid` → reveal, anything else
→ 503. This is `SettleCheckoutSessionAsync` (§stripe-session-verdict), shared with the same-key resume. Liveness caveat: Stripe replays a stored answer for a reused key, so if the first expire
drew a Stripe 500 the void keeps answering 503 (key kept, safe) until the page lapses at its pinned
expiry, after which the read says `expired` and the void succeeds.

**A payment on a voided or expired intent.** `StripeWebhookInbox` logs Critical ("… reached funding
intent …, which is voided/abandoned") and leaves the terminal row alone. The on-ramp and tenant
top-up handlers credit from the payment, not the intent's state, so the money may or may not have
been credited; the operator steps are in `RUNBOOK.md` §3 (Common diagnostics).

## §settlement-read-failure — a read that cannot confirm state must fail, not guess

`FiatRailProvider.ProjectAsync` re-reads Stripe to report `SettlementState`. When that re-read
errors, the claim may already be a paid, closed intent — reporting the `NotStarted` default would
tell a payer who already paid "waiting for your payment", inviting a second charge. `ProjectAsync`
instead fails the whole projection with `AzoaErrorCodes.DependencyUnavailable` (503), so
`BeginCheckoutAsync` and `GetIntentAsync` (and therefore `FiatCheckoutController.Start`/`Get`) answer
with a retryable failure rather than a lying 200. The one projection that skips the re-read is a
begin's own first answer: it is built from the create's response (`created.Result`), because that
request just won the attach, so the URL never left the node and nothing can have been paid on it;
a second read there only added a Stripe call per checkout and a spurious 503. The oasis-sleek frontend's
`isDefiniteRefusal` (`frontend/src/lib/persisted-request-key.ts`) already treats every 5xx as "keep
the saved key and retry", so this needs no frontend change to stop being unsafe.

## §connected-account-shape — Stripe-managed risk, no legacy `type` (verified 2026-11-29)

The Escherbridge platform account uses Stripe-managed risk. Verified against its test mode on 2026-11-29: `POST /v1/accounts`
with `type=express`, or with `controller[losses][payments]=application` (platform as losses collector), is refused with
400 "You tried to create an Accounts v1 connected account using the legacy `type` field with your platform as the losses
collector. Use Accounts v2, remove `type`, and set `losses_collector` to `stripe`...". Accepted, and what
`StripeConnectedAccountShape` sends: `capabilities[transfers][requested]=true`, `controller[stripe_dashboard][type]=express`,
`controller[requirement_collection]=stripe`, `controller[losses][payments]=stripe`, `controller[fees][payer]=application`,
plus `settings[payouts][schedule][interval]=manual` (the manual schedule applied; fees payer `account` was also accepted).
Such an account reads back `type: "none"`, `controller.type: "application"`.

Consequences: nothing downstream may key on the account `type` (the person still sees the Express dashboard, but
`StripeConnectedAccount.AccountType` is informational); readiness stays `payouts_enabled`. The gateway stays on the v1
form-encoded API; Accounts v2 and the Stripe SDK are deliberately not adopted. The new shape is adopted per claim by the
stamping cutoff below, so an in-flight old-shape create replays its original bytes.

Refusals: `StripeConnectGateway` logs Stripe's error `type`, `code`, `param` and `decline_code` beside the correlation id
(`StripeErrorDetail`). Never the free-text `message`: it can echo emails and bank details. The person still sees only the
fixed message.

## §stamping-cutoff — a replay sends the bytes of its first attempt

Stamping changes the request body of every create (and the account create changes shape), while idempotency keys stay the
same. A create whose response was lost before a deploy and replayed after it would therefore get Stripe's
`idempotency_error` (mapped to busy), retry until Stripe prunes the key (~24 h), and could then create a second transfer or
payout. §expiry-pin's rule applies: a replay sends the exact bytes of the first attempt.

**Rule.** `Fiat:BrandStampingStartedAt` (an instant; unset = stamping OFF and the old account shape). Each create asks
`FiatOptions.CredentialsForCreate(environment, firstAttemptAt)` once, with the durable row's own first-attempt time, never
"now": stamp (and, for accounts, the managed-risk shape) only if `firstAttemptAt >= BrandStampingStartedAt`. The decision rides
on `StripeCredentials.StampBrand` into the one chokepoint, `StripeBrandStamp.Apply`. First-attempt times used:
checkout and account = `hosted_session.creation_started_at`; bank payout = `fiat_payout.bank_payout_started_at`; funding-transfer
reversal = `recovery_started_at`; on-ramp refund = `refund_started_at` (each cleared when the key's attempt counter bumps, so a
new key is a new first attempt); the funding transfer = the creation time of its idempotency pay claim.

**Deploy step.** Deploy the code first (it changes no request bytes while the setting is unset), then set
`Fiat:BrandStampingStartedAt` to an instant after the deploy finished. Until then new payout accounts still use the legacy
shape, which Stripe refuses on this platform; so set it promptly. Never move it earlier once set.
The value is set once, to an instant after the deploy that introduced stamping finished, and is never moved earlier afterwards;
moving it earlier re-exposes replays that were in flight at that deploy. (No runtime check: a value earlier than process start is normal on every restart.)

## §brand-stamp — every create names its owner (`eb_brand`)

Three brands share one Stripe account and this node's webhook endpoint hears all of them. Every create this node sends
carries metadata `eb_brand=azoa`, `eb_kind` (checkout, connected_account, transfer, transfer_reversal, bank_payout, refund)
and `eb_ref` (the node's own row: intent id, payout claim, payout id). Checkout also stamps the PaymentIntent through
`payment_intent_data[metadata]` so the charge, refund and dispute events inherit it. The stamp is applied in exactly one
place, `StripeBrandStamp.Apply`, called from both gateways' `SendAsync`; a POST path with no rule throws, so a new create
cannot ship unstamped (`StripeBrandAndAccountShapeTests`). `account_links`, `expire` and account updates create nothing and
are listed as exempt. The stamp is a hint for ownership, never the authority: see `Services/Fiat/AGENTS.md`
§shared-account-ownership.
