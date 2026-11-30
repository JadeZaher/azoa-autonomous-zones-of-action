# Commerce/Harness

`CommerceStripeHarness`: a `FakeStripeHandler` (platform balance seeded) plus the real `StripeCommerceGateway`, brand stamping on.
Tests here drive the adapter's public seam against the fake; nothing is mocked. Flows: refused reversal on an empty connected balance,
timeout then same-key retry yields one transfer, every unknown outcome stays ambiguous, platform shortfall is a distinct refusal,
account create is stamped and replay-safe, and one shared balance holds both rails plus a foreign brand.
