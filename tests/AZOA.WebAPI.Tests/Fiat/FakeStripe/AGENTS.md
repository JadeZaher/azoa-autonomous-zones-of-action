# Fiat/FakeStripe

In-memory Stripe REST fake for tests. `FakeStripeHandler` is an `HttpMessageHandler`; the real
`StripeGateway` / `StripeConnectGateway` run unchanged against it. Test-support only.

## Wiring

```csharp
var stripe = new FakeStripeHandler();
var gateway = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);
var connect = new StripeConnectGateway(stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);
await gateway.CreateRefundAsync(stripe.Credentials, paymentIntentId, 400, "intent", "key");
```

`HttpClientFactory` hands out a client for any name; `Credentials` carries `FakeStripeHandler.BaseUrl`.
To back a DI container, register `stripe.HttpClientFactory` as `IHttpClientFactory` (a test host's `"stripe"`
named client may also use `ConfigurePrimaryHttpMessageHandler(() => stripe)`).

## Semantics

- **Idempotency** (POST + `Idempotency-Key`, scoped by `Stripe-Account`): same key + same params replays the stored
  response (`FakeStripeOutcome.Replayed`, no second effect); same key + different params is HTTP 400
  `idempotency_error`. Only requests that applied are stored, so a validation refusal does not burn its key.
  `HoldIdempotencyKeyInFlight(key)` makes same-key POSTs answer 409 `idempotency_key_in_use`.
- **Crash injection** (`InjectFault(method, pathPrefix, fault, times)`): `DropResponseAfterApply` /
  `TimeoutAfterApply` apply the effect (and store the idempotent response) then throw `HttpRequestException` /
  `TaskCanceledException`; `FailBeforeApply` / `TimeoutBeforeApply` throw before any effect; `ServerErrorBeforeApply`
  answers 500 without effect and is not stored.
- **Recording**: `Calls` / `CallsTo` expose method, path, decoded query and form, `Idempotency-Key`, `Stripe-Account`,
  `Stripe-Version`, outcome, status and whether the response was delivered.
- **Objects**: PaymentIntent (create/confirm/capture/cancel/retrieve, `expand[]=latest_charge.balance_transaction`),
  Checkout Session (create/retrieve/expire; 30 min..24 h `expires_at`), refunds (create/get/list by
  `payment_intent`/`charge`), transfers (create/get/list by `transfer_group`/`destination`), transfer reversals,
  balance, events (`type`, `created[gte|lte]`, `limit`, `starting_after`). Ids are deterministic per handler
  (`pi_`, `cs_`, `ch_`, `txn_`, `re_`, `tr_`, `trr_`, `evt_`).
- **Drivers**: `ConfirmPaymentIntent`, `CompleteCheckoutSession(paid)`, `SetBalance`, `EnforceBalance`
  (`balance_insufficient` on transfers), `FeeMinorUnits`.
- **Connect** (`FakeStripeHandler.Connect.cs`): `POST /v1/accounts` refuses the legacy `type` field and any shape
  whose losses collector is not `stripe`, with the message real Stripe returned on the Escherbridge platform in test
  mode (2026-11-29, `LegacyAccountShapeRefusal`); the accepted shape answers `type: "none"`, `controller.type:
  "application"`. Also account read/update/list, `POST /v1/account_links`, `GET /v1/charges/{id}`.
  `CompleteAccountOnboarding` flips an account to transfers-active / payouts-enabled; `LastEventBody(type)` is a
  deliverable webhook body.
- Disputes: `OpenDispute(paymentIntentId)` emits `charge.dispute.created`; `GET /v1/disputes?payment_intent=` lists them.
- Not modelled: bank payouts, webhooks delivery/signing (build
  signed bodies with `StripeWebhookSignature`). Unmodelled paths answer 404 so a missing endpoint is loud.
- Requests are serialised under one lock, so there is no real concurrency inside the fake; use
  `HoldIdempotencyKeyInFlight` to exercise the in-flight 409.

## Connected balances and shared-account mode (commerce s2)

- Each connected account has its own balance: a transfer credits its destination, a reversal debits it. `SetConnectedBalance` /
  `ConnectedBalance` drive and read it. With `EnforceConnectedBalance` a reversal larger than the destination's balance is
  refused 400 `balance_insufficient` (Stripe-managed risk); the refusal applies nothing and is not stored under the key.
- `AddForeignTransfer(destination, amount, currency, brand)` draws from the same platform balance with another brand's
  `eb_brand` stamp, so one fake models the shared Stripe account holding the unit rail's, commerce's and a foreign brand's objects.
