# Payment delivery recovery

`FiatEventDispatcher` uses only the persisted, signature-verified event correlation.
Webhook delivery and recovery invoke the same idempotent handlers. Each handler
refetches provider authority before value effects. A different environment fails
before handler execution. Record references are normalized before GUID parsing.

`FiatEventRecoveryWorker` retries unfinished events every minute in bounded batches,
ordered by attempt count so old repeatedly pending events do not starve new work.
The existing outcome CAS preserves an applied event against stale failure writes.
Handlers remain responsible for effect idempotency across duplicate events and workers.
The operator replay route shares the hardened Operator policy and financial limiter.

The worker also reconciles pending operator refunds from their stored provider IDs.
It never chooses a new refund key after uncertain acceptance. API/refund contracts
are documented in `OnRamp/AGENTS.md`.

## §recovery-cap — the sweep stops replaying an event after 60 attempts (round 4)

`FiatEventRecovery.SweepAsync` used to replay every `Received`/`Failed` event every minute forever
(an `AcceptedPending` outcome is stored as `Received`). It now selects only rows with
`attempt_count < MaxAutomaticAttempts` (60 ≈ one hour of one-minute ticks, ample for chain
confirmation). Past the cap the row stays on the operator board (`ListNeedingOperatorAsync`,
statuses unchanged) and the operator replay route still applies it; nothing is marked applied or
dropped. The refund-reconciliation half of the sweep is unaffected.

## §intent-lost-cas — a lost intent transition is re-read, never assumed done

`FiatCheckoutIntentEventHandler` moves the funding intent with a state-version CAS
(`TryTransitionAsync`). A lost CAS used to be read as "another delivery already made this exact
transition" and answered `Applied` (or `AcceptedPending` for a park). That was only true while every
racer wrote the same target. With `SurrealTransientConflict` retry in the store, a genuine race now
surfaces as a CAS miss: a `checkout.session.completed` delivery that PARKS an async payment
(`AwaitingOutcome`) can beat `checkout.session.async_payment_succeeded` at the same version, and the
old answer marked the success applied while the row stayed `processing` forever.

`SettleLostTransitionAsync` re-reads the row after a null transition: the target state → the
success outcome; any terminal state → `Applied` (the single terminal write already happened); anything
else → `Failed`, so Stripe redelivers (and `FiatEventRecovery` re-sweeps) and the next attempt decides
on the new row. A payment event (`completed` / `async_payment_succeeded`) that finds the intent
`ABANDONED` — voided by its request key or expired — is logged at **Critical**, the level
`appsettings.Production.json` emits, because it means money may have landed under a key the node told
the client to release (`Providers/Fiat/AGENTS.md` §same-key-replay-codes). The settlement handler still
credits a confirmed payment; the log is what makes the contradiction visible.

## §shared-account-ownership — other brands' money events are acknowledged and ignored

The Stripe account is shared with two other brands (`eb_brand=aevani`, `eb_brand=glitxz`; this node stamps `azoa`, see
`Providers/Fiat/AGENTS.md` §brand-stamp). The webhook endpoint is subscribed to every event and is not changed, so the node
decides ownership per event, in this order:

1. **Own row wins.** If this node holds a durable row for the object (an on-ramp lot by charge or payment, a payout, a
   transfer, a connected account) it is ours, whatever its metadata says.
2. **Foreign stamp.** No row, and the re-fetched charge carries `eb_brand` with a value other than `azoa`: foreign. The
   delivery is acknowledged 2xx, nothing is written to `fiat_reversal` or any money table, and one Information log line
   (`Ignored a ... delivery for a Stripe object this node does not own (brand=...)`) is the only note. The stamp is read from
   the re-fetched charge, never from the event body ("the body is not an authority").
3. **No row, no stamp.** Unchanged: it may be this node's own object from before stamping, so a refund still lands
   `Unmatched` for the operator.
4. **A lookup error is an error.** A failed re-fetch is `Failed` (5xx, Stripe retries), never "foreign". That includes
   `resource_missing`: other brands' charges are readable on the shared account, so it can only mean this node's credentials
   point at the wrong account or mode, exactly when its own refunds would vanish. It stays retryable and is logged at Warning
   with the object id.

Applies to `FiatReversalEventHandler` (refunds and disputes; a dispute is classified through its charge, which is what
carries the stamp) and, unchanged, to `TenantPayoutTopUpReversalHandler`. Payout and transfer
handlers already key on this node's own payout row and ignore anything without one.

**Goods rail (`IStripeObjectOwnership`, `Providers/Stripe/Ownership/`).** A different question from the brand stamp: "does the
commerce (goods) rail hold a row that created this object?". `FiatReversalEventHandler` takes it as an OPTIONAL last constructor
parameter; with nothing registered (today) the check is skipped and the handler behaves as before. When registered it is
consulted only when NO unit lot matches the charge (an own lot wins and the goods rail is never asked), and BEFORE the
foreign-stamp check. Goods-owned means `Ignored`, no `fiat_reversal` row. A failed read is `Failed` (retried, never "foreign" or
"goods"), counted by `azoa.fiat.goods_ownership_read_failures` and logged as event `GoodsOwnershipReadFailed`. The lookup is by
`(environment, account, PaymentIntent)` against commerce's payment and claim rows; a platform event passes no account and commerce
resolves it from its broker bindings. Preconditions for registering it in production: `Providers/Stripe/Ownership/AGENTS.md` section registration-gate.

**The inbox.** `fiat_event` rows hold ids and a payload digest, never the body, so a foreign event leaves one `Ignored` row
with ids (no money, no payload). It is kept because the row is what answers Stripe's redelivery without re-running handlers;
dropping foreign rows before admission would need a row lookup per delivery for no money benefit. Revisit if the volume from
the other brands becomes a cost: the cheap cut is to skip admission for events whose body names a foreign `eb_brand` on a
non-money object.
