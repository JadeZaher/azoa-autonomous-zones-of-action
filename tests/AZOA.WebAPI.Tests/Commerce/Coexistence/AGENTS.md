---
type: Module Notes
title: Commerce coexistence tests
tags: [tests, commerce, fiat, coexistence]
---

# Rail coexistence tests

Real SurrealDB (commerce goldens + `fiat_reversal` + `on_ramp_lot`), the real `StripeReversalFactSource` over FakeStripe, the real
`FiatReversalEventHandler`, `SurrealFiatReversalLedger` and `CommerceStripeObjectOwnership`. Only the saga coordinator is a mock (never reached).
Endpoint: `AZOA_TEST_SURREAL_ENDPOINT` (default `http://127.0.0.1:8020`); `[CoexistenceFact]` skips when unreachable unless `AZOA_REQUIRE_REAL_SURREAL=1`.

- One namespace per test: FakeStripe numbers ids from 1 and ownership matches by id, so a shared namespace would cross-contaminate.
- Mutation check: inverting `if (!owned.Result)` in `FiatReversalEventHandler.IgnoreIfGoodsOwnedAsync` turns five tests red (goods refund, goods dispute, charge-id-not-yet-recorded, dashboard unit refund, legacy unit refund).
- Not covered here: the unit inbox/dispatcher and `StripeWebhookController` (the handler is driven at its `ApplyAsync` seam); a unit charge WITH an on-ramp lot (existing `ReversalTests` cover it unmodified).
