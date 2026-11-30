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
- The answer is `AZOAResult<bool>`: a failed read is an error (the unit handler returns `Failed`, Stripe redelivers), never `false`
  and never "goods". Only a clean "no row" is `false`.
- Ids are matched without the Stripe account: the unit rail has one platform account and Stripe ids are globally unique.

## §wiring
`FiatReversalEventHandler` takes the interface as an OPTIONAL last constructor parameter. Unregistered means the check is
skipped and behaviour is exactly the pre-coexistence handler. Registration (`AddCommerceObjectOwnership`) is the join slice's call.
The handler asks only when it has NO row of its own for the object: an own durable row wins, as in
`Services/Fiat/AGENTS.md` §shared-account-ownership, and the goods check composes before the foreign-stamp check.
