---
type: Module Notes
title: Providers/Stripe/Commerce — commerce Stripe adapter
tags: [stripe, commerce, idempotency, outcome-classification]
---

# Providers/Stripe/Commerce

`IStripeCommerceGateway` / `StripeCommerceGateway` (commerce Phase 0a-i, slice s2). Not registered in DI and not routed: nothing in production calls it yet. It reuses the `Providers/Stripe` parsers, `StripeCredentials`, `StripeConnectedAccountShape` and `StripeBrandStamp`, and must not reference `Services/Fiat/**` (unit-rail service code).

## §outcome-classification

Calls return `StripeCommerceOutcome<T>` (`Succeeded | Refused | Ambiguous`) instead of the unit rail's collapsed `AZOAResult` codes, because a money path must know whether it may record a failure.

- **Ambiguous** (unknown whether Stripe applied it): timeout, dropped connection, 5xx, 408, 409 (key in flight), 429, `idempotency_error`, and a 2xx whose body cannot be read. Never final; resolve by replaying the same key or find-first (`ListTransfersByGroupAsync`), never by retrying blind or marking failed.
- **Refused** (definite): any other 4xx. `balance_insufficient` is reason-coded per operation: on a transfer create it is `PlatformBalanceInsufficient`; on a transfer reversal it is `ConnectedBalanceInsufficient`.
- Caller cancellation is rethrown, not classified.

## §reversal-refusal

Connected accounts use Stripe-managed risk (`controller.losses.payments=stripe`), so Stripe can refuse a reversal when the connected account's balance is empty. That refusal is final for that attempt and does not burn the idempotency key; the caller records a reversal shortfall (ledger kind `reversal_shortfall`) and may retry the same key once funds exist.

## §replay-bytes

The form is built deterministically from the request and stamped at one chokepoint (`StripeBrandStamp.Apply`), so a replay under the same key sends identical bytes. Account creation always uses the post-cutoff shape (`StripeConnectedAccountShape.Fields`); commerce has no pre-cutoff claims.

## Deferred

Refund create/get and balance reads are not wrapped yet; add them when the refund flow (later slice) needs a typed outcome.
