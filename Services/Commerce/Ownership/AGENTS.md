---
type: Module Notes
title: Services/Commerce/Ownership - goods side of rail coexistence
tags: [commerce, stripe, coexistence]
---

# Services/Commerce/Ownership

Spec 8.4 (B1 coexistence), I16. Interface and rationale: `Providers/Stripe/Ownership/AGENTS.md`.

## §ownership
`CommerceStripeObjectOwnership` is true when `commerce_payment` (PaymentIntent or charge id), `commerce_payment_claim`
(PaymentIntent id, which exists before the payment row) or `commerce_refund` (refund id) names the object in that environment.
Reads only; any exception is an error result. Lookups are by `(environment, id)` without the account: no index starts that way,
so these are scans until an `(environment, stripe_payment_intent_id)` / `stripe_charge_id` index is added (Models/Commerce, slice
s3's directory). Cost is bounded: the unit handler asks only for objects it has no row of its own for.

## §quarantine
`CommerceForeignObjectRecorder` is the 8.4 step-4 record for an object neither rail owns: one `stripe_foreign_object` row per
`(environment, account, id)`, `count` incremented per sighting, hints kept from the first. It never creates or touches a payment,
refund or ledger row. The commerce webhook endpoint (later slice) calls it; the unit handler does NOT (it acknowledges and writes nothing).
