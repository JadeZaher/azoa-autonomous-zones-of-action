---
type: Module Notes
title: Services/Commerce/Ownership - goods side of rail coexistence
tags: [commerce, stripe, coexistence]
---

# Services/Commerce/Ownership

Spec 8.4 (B1 coexistence), I16. Interface and rationale: `Providers/Stripe/Ownership/AGENTS.md`.

## §ownership
`CommerceStripeObjectOwnership` is true when `commerce_payment` or `commerce_payment_claim` (which exists before the payment row) holds the
PaymentIntent in that environment and on that Stripe account. Three projection reads (`SELECT VALUE`, never `SELECT *`, so a row/model
mismatch cannot fail the read): payment and claim are equality lookups on their unique `(environment, stripe_account_id,
stripe_payment_intent_id)` indexes. A null account is resolved from non-revoked broker bindings (`BrokerAccountsStatement`, a scan of a
tiny table). Any exception is an error result.

## §quarantine
`CommerceForeignObjectRecorder` is the 8.4 step-4 record for an object neither rail owns: one `stripe_foreign_object` row per
`(environment, account, id)`, `count` incremented per sighting (atomic UPSERT on a deterministic id, retried on a transient write
conflict). It never creates or touches a payment, refund or ledger row. The commerce webhook endpoint (later slice) calls it; the
unit handler does NOT.
Hints keep only `azoa_rail`, `azoa_tenant`, `transfer_group`, `eb_brand`, `eb_kind`, `eb_ref`, values trimmed to 64 characters; anything else
(emails, names, other payload fields) is dropped. The first sighting's hints win.
