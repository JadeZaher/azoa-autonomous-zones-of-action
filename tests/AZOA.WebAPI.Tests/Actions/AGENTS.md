# Action tests

## handler-delegability

`HandlerDelegabilityMap` classifies every `IActionNodeHandler` in `Services.Actions.Handlers` as NoValue, ValueCapped or NeverDelegable; `HandlerDelegabilityTests` reflects over the production assembly and fails on an unclassified handler, a stale entry, a must-never handler not NeverDelegable, or a handler overriding `RequiresChainCapability` that is not NeverDelegable. Data and test only; no runtime reader. Anything touching value, authority, governance, holons or wallets is NeverDelegable; ValueCapped is unused until a capped delegation policy exists.

The workflow designer HTTP fixture uses the generic `HostBuilder` with `ConfigureWebHost(...UseTestServer())`, matching the repository's delegated-credential and OAuth host tests and the installed TestHost 10 API. Direct `WebHostBuilder` and the `TestServer(IWebHostBuilder)` constructor are obsolete in .NET 10. Startup is awaited before obtaining clients; every test disposes its client and asynchronously stops/disposes the host. Failed startup disposes the partially initialized host and rethrows the original exception.

The tests retain live-tenant ownership/revocation, non-tenant/cross-owner/delegated rejection, role checks, canonical shared tenant request budgets and consent/no-provider-call assertions. This hosting change does not replace policy behavior with mocks.

The UI03 closed-catalog correction separates private provider ID selection from the public reply. Service/transport regressions cover required fields, extra narrative/config properties, numeric/unknown enums, malformed output, no retries, unchanged privacy/cancellation, whole-answer uncertainty and actual non-null graph readiness. Canonical planning payloads contain fixed enums/flags only; professional-review questions remain nonblocking for planning. Direct policy tests retain resource/holon/hold provenance, config, unsupported-node and cyclic-graph boundaries after arbitrary model graph generation was removed. These authored cases require the coordinator's final collected sweep; no source-only edit is a test pass.
