---
type: Module Notes
title: Providers/Stripe/Ownership - who owns a Stripe object
tags: [stripe, commerce, fiat, coexistence]
---

# Providers/Stripe/Ownership

`IStripeObjectOwnership` is the neutral seam of the shared-account coexistence rule (spec 8.4, B1): the unit rail asks
"does commerce hold a row that created this object?" and never learns what commerce is. Commerce implements it
(`Services/Commerce/Ownership/`); the unit rail consumes only this interface.

## §contract
- Authority is commerce's own rows (I16), never metadata or the `eb_brand` stamp.
- The key is `(environment, stripe account, PaymentIntent id)`. The question is asked with the PaymentIntent because every goods
  object (charge, refund, dispute) hangs off one, and a refund or dispute on a goods charge resolves through the charge's
  row (spec 8.4 step 4). There is deliberately no refund-id or charge-id lookup: the reversal events carry neither a commerce
  refund id nor a charge column to index, and adding either index would change the already-shipped `commerce_payment` golden.
- The unit rail does not know the platform account (no config, and Stripe's charge JSON does not carry it). It passes the event's own
  `account` (null for platform events) and commerce resolves null to the account(s) its non-revoked broker bindings pin.
- The answer is `AZOAResult<bool>`: a failed read is an error (the unit handler returns `Failed`, Stripe redelivers), never `false`
  and never "goods". Only a clean "no row" is `false`.

## §wiring
`FiatReversalEventHandler` takes the interface as an OPTIONAL last constructor parameter. Unregistered means the check is
skipped and behaviour is exactly the pre-coexistence handler. The handler asks only when it has NO row of its own for the object:
an own durable row wins, and the goods check composes before the foreign-stamp check (`Services/Fiat/AGENTS.md`
section shared-account-ownership).

## §registration-gate
Do not call `AddCommerceObjectOwnership` in production until ALL hold:
1. The goods rail writes `commerce_payment_claim` BEFORE it creates any PaymentIntent, and stamps every goods object. Otherwise a
   goods refund or dispute arriving ahead of its row lands in the unit rail as `Unmatched`.
2. Lookups stay indexed and account-scoped: payment and claim by their `(environment, stripe_account_id, stripe_payment_intent_id)`
   unique indexes (proved by `Every_ownership_lookup_is_served_by_its_unique_index`). The broker-binding read is a table scan over
   one row per sub-product; add an `(environment, mode)` index (a forward migration) if bindings grow.
3. The quarantine recorder's hint allow-list (`Services/Commerce/Ownership/AGENTS.md` section quarantine) is unchanged.
4. The full `AZOA.WebAPI.Tests` and the HTTP integration projects pass with the registration in place.
