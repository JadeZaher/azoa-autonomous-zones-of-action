# Commerce credential seam tests

Flow tests through `ICommerceCredentialResolver` as `AddCommerceCredentials` registers it: real SurrealDB rows from the
committed `commerce_credential_binding` golden, the real `StripeGateway`, and the fake Stripe.

- `CredentialSeamHarness`: own namespace per class; `MultiAccountStripe` answers `GET /v1/account` per bearer key
  (401 for unknown keys) and forwards every other path to `Fiat/FakeStripe/FakeStripeHandler`, recording the key each
  request carried. The fake on main has no multi-account notion or `/v1/account` route; if s2 adds one, replace
  `MultiAccountStripe` with it.
- `TestOwnKeysSource`: the Phase 3b plug point (installed via `UseCommerceKeySource`) filled from a map, so a second binding (own-keys shape, second fake
  account) runs the real resolver path.
- Sentinel keys contain `SENTINEL`; every refusal is asserted not to contain it.
- Endpoint: `AZOA_TEST_SURREAL_ENDPOINT` (default `http://127.0.0.1:8020`); `[RealSurrealFact]` skips when unreachable
  unless `AZOA_REQUIRE_REAL_SURREAL=1`.
- Mutation-checked (each turned at least one test red): env-prefix guard, account check, cache key, draining state gate, signature burst opening the circuit, recovery backoff, tail parent re-read.
- `TestOwnKeysSource` is installed with `UseCommerceKeySource` (no "last registration wins"); `ManualClock` drives the circuit cooldown; `CapturedLogs` proves critical lines carry no sentinel.
