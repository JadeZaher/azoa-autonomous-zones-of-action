# Services/Commerce/Credentials — the credential seam (Phase 0a-i, slice s4)

Spec: `conductor/tracks/marketplace-commerce_20261128/spec.md` §8.0 (seam, node account context), §8.1 (broker keys,
breaker, rotation), §8.9 (draining tail), I17, O27/D58, O35/O35a. Rows: `Persistence/SurrealDb/Models/Commerce/AGENTS.md` §binding-claims.

This directory is the **only** commerce code that reads `Commerce:Stripe:*` or constructs `StripeCredentials`.
`tests/AZOA.WebAPI.Tests/Architecture/CommerceCredentialSeamTests.cs` enforces it over `Services/Commerce/**`,
`Controllers/Commerce*` and `Providers/Stripe/Commerce/**` (the gateway adapter may take `StripeCredentials` as a
parameter but not construct one). Commerce never reads `Fiat:*`/`FiatOptions`: the unit rail keeps its own key.

## §resolve — order of checks (`CommerceCredentialResolver`)
1. Binding row from the caller's durable row (`ResolveForRowAsync`, `ResolveForTailAsync`) or the single active binding
   of (sub-product, environment) (`ResolveForNewWorkAsync`). The row's sub-product and environment must match the binding.
2. State gate: `active` serves all; `draining`/`retiring` serve **tail** only (refund, dispute, transfer reversal, debt,
   set-off undo), and only when the tail's parent carries the same binding id; parent unknown -> `TailParentMissing`
   (the caller quarantines). `revoked` and `pending_verification` refuse.
3. `compromised` -> `KeyCompromised` (refunds park, see §o35a).
4. Pin by mode: broker must pin the broker account; own-keys must **not** (the rule s3 could not index).
   Unknown broker account -> refuse both modes (fail closed).
5. Key from the mode's `ICommerceKeySource`; node circuit (broker only).
6. Environment prefix on every resolve: `rk_{environment}_` only; `sk_` and the other environment refuse before any call.
7. Account check: `GET /v1/account` with the key must return the pinned id; mismatch is a refusal. 401/403 ->
   `CredentialsRejected` and (broker) the node circuit opens.

Per-response pin: callers pass each Stripe object's account to `CommerceStripeContext.CheckResponseAccount`.

## §cache
`CommerceAccountCheckCache` caches only "this tuple passed the account check": key = (binding id, environment, pinned
account, HMAC-SHA256 of the key under a per-process random salt). It never stores a key or a context, so it cannot
hand one binding's credentials to another; a rotated key or a different binding misses and is probed again. TTL
`Commerce:Stripe:AccountCheckCacheSeconds` (600). Mutation-checked: dropping binding id/account from the key turns the
cache-isolation flow test red.

## §key-material
- Broker (0a-i): node config `Commerce:Stripe:{test|live}:RestrictedKey` (Railway variables
  `Commerce__Stripe__test__RestrictedKey` etc.; s8 adds empty slots to appsettings). The slot path is built from the
  binding's **environment**, never from the row: a broker `key_refs` may only be absent or `{ money: "RestrictedKey" }`,
  anything else refuses (`KeyRefInvalid`) so a row cannot point the resolver at another config key.
- Broker account id (0a-i): `Commerce:Stripe:{env}:BrokerAccountId`, a stand-in for `commerce_claim(kind=broker)`
  (0a-ii). Swap `ICommerceBrokerAccountSource`; no call site changes.
- Own-keys: `OwnKeysUnavailableKeySource` refuses (`OwnKeysUnavailable`). Phase 3b registers a `commerce_secret`-backed
  `ICommerceKeySource` (envelope encryption, §8.5); the resolver picks the **last** registered source per mode.
- Webhook secrets: `{Account|Connect}WebhookSecret[Previous]` (`whsec_`), via `BrokerWebhookSecrets`.

## §secrets
Keys live in options and in `StripeCredentials` only for the call. `CommerceStripeContext` exposes them through a
method (not a property), overrides `ToString`, and throws on JSON serialisation. Refusal messages and boot failures
name config paths and states, never values. Logs carry environment and reason only. Known gap outside this slice:
`StripeCredentials` is a `record struct`, so its compiler-generated `ToString` prints `SecretKey`; never log one
(flagged for `Providers/Stripe`, s8/security review).

## §node-config (boot check)
`CommerceStripeNodeOptionsValidator` + `ValidateOnStart`: a non-empty key slot must be `rk_{env}_` (`sk_` named as
refused), webhook secrets `whsec_`, broker account `acct_`, and a key needs a broker account. Empty = environment not
configured; resolves refuse `KeyNotConfigured`.

## §breaker
`CommerceNodeKeyBreaker` (in-memory, per environment): opens on a 401/403 to the broker key or a signature-failure burst
(`SignatureBurstThreshold` in `SignatureBurstWindowSeconds`, reported by the webhook slice). While open every broker
resolve refuses except `KeyHealthProbe`. A passing health probe or operator reset closes it. In-memory by design for
0a-i: after a restart the first call re-trips it. Own-keys trips the partner breaker (`sub_product_state.circuit`, 3b).

## §health-probe
`CommerceNodeKeyHealthProbe` / daily `CommerceNodeKeyHealthWorker`: fresh account check of `RestrictedKey` and of
`RestrictedKeyNext` if set. The 180-day idle limitation blocks transfers/payouts only and Stripe exposes no read for it
(unverified); detecting it needs a transfer-capability probe, deferred to the payouts slice.

## §o35a — refunds waiting on credentials
Resolver side only: `CommerceCredentialRefusal.AwaitsCredentials` is true for `KeyNotConfigured`,
`CredentialsRejected`, `KeyCompromised`, `CircuitOpen`, so the refund slice parks the refund in
`awaiting_credentials` instead of failing it. The resolver never resumes anything. The resume rule (always find-first
by PaymentIntent + idempotency key before resending; revocation reason `rotated|leaked`, default `leaked`, operator
acknowledgement for `leaked`) belongs to the refunds slice (s9) and a later reason column: s3 modelled only
`compromised: bool` (default false), which the resolver treats as "leaked, refuse".

## §architecture
Forbidden outside this directory in commerce code: identifiers `StripeCredentials`, `CommerceStripeNodeOptions`,
`CommerceStripeEnvironmentSlots`, `FiatOptions`, `ICommerceKeySource`, `BrokerNodeConfigKeySource`, `CommerceKeyLookup`;
string literals matching `Commerce:Stripe`, `Commerce__Stripe` or starting `Fiat:`. Planted-bypass cases prove the rule
goes red.

## Registration
`services.AddCommerceCredentials(configuration)` (the join slice calls it from `Program.cs`). Requires
`ISurrealExecutor` (scoped) and the `stripe` named `HttpClient`.
