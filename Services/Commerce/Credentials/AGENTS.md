# Services/Commerce/Credentials — the credential seam (Phase 0a-i, slice s4)

Spec: `conductor/tracks/marketplace-commerce_20261128/spec.md` §8.0 (seam, node account context), §8.1 (broker keys,
breaker, rotation), §8.9 (draining tail), I17, O27/D58, O35/O35a. Rows: `Persistence/SurrealDb/Models/Commerce/AGENTS.md` §binding-claims.

This directory is the **only** commerce code that reads `Commerce:Stripe:*` or constructs `StripeCredentials`
(enforced by `tests/AZOA.WebAPI.Tests/Architecture/CommerceCredentialSeamTests.cs`, §architecture). Commerce never
reads `Fiat:*`/`FiatOptions`: the unit rail keeps its own key.

## Before `AddCommerceCredentials` is registered in production (security review of PR #36)
All eight must hold; the join slice (s8) checks them off:
1. **H1** a signature burst never opens the money circuit; an observed 401/403 never opens it directly (one single-flight
   platform probe must confirm); an open circuit recovers by a bounded on-demand probe (done here).
2. **H2** tails re-read their parent row; kind must fit the parent table (done here).
3. **One gateway wrapper** is the only consumer of `CommerceStripeContext.GatewayCredentials()` (§gateway-wrapper; not
   built in this slice). It must: check `context.Permits(operation)` before every call and confine tail calls to the
   payment/transfer `context.Parent` names; pass the expected connected account (`Stripe-Account`) for every call made on a
   connected account; call `ObserveResponseAsync(status, error.code, account)` after every response; compare `livemode`
   with `context.Environment` on every 2xx; and treat a missing account on an object type that should carry one as a
   refusal, not a pass.
4. **Webhook slice**: an empty `BrokerWebhookSecrets` list means *reject the delivery*, never "skip verification".
5. **Callers authorise the principal against `subProductId`** before calling the resolver: it has no caller identity
   and will resolve any binding it is pointed at.
6. **Hardened architecture test** (namespace scope, unit-rail members, config pieces, global usings) is green (done here).
7. **M2**: malformed config disables commerce without stopping the host (done here, §node-config).
8. **Key permissions + base URL**: the restricted key has the RUNBOOK §10 permissions including Account: read;
   `ApiBaseUrl` is `https://api.stripe.com` (validated; only a test-registered `CommerceStripeTestOverrides` instance can
   relax it, no configuration key can).

Accepted residual risk (§architecture): the text scan cannot follow a call from commerce code into a non-commerce helper
that itself calls the unit rail's `CredentialsFor`/`CredentialsForCreate`. Planned control: make those `FiatOptions`
members `internal` to the unit rail (join slice s8 or later; `Providers/Fiat` is not changed here).

## §resolve — order of checks (`CommerceCredentialResolver`)
1. Binding row from the caller's durable row (`ResolveForRowAsync`, `ResolveForTailAsync`) or the single active binding
   of (sub-product, environment) (`ResolveForNewWorkAsync`). The row's sub-product and environment must match the binding.
2. Tails: §tail-parents. State gate: `active` serves all; `draining`/`retiring` serve **tail** only; `revoked` and
   `pending_verification` refuse.
3. `compromised` -> `KeyCompromised` (refunds park, §o35a). Invalid config -> `Misconfigured`.
4. Pin by mode: broker must pin the broker account; own-keys must **not**. Unknown broker account -> refuse both modes.
5. Key from the mode's `ICommerceKeySource`.
6. Environment prefix on every resolve: `sk_{environment}_` or `rk_{environment}_` only; the other environment and other prefixes refuse before any call.
7. Node circuit (broker): open -> `CircuitOpen`, except one recovery probe per cooldown (§breaker).
8. Account check: `GET /v1/account` must return the pinned id; mismatch refuses. 401/403 -> `CredentialsRejected` and the
   circuit opens; 403 with Stripe's permission message -> `KeyLacksPermission`, circuit untouched.

## §tail-parents
`ResolveForTailAsync(tail, CommerceParentRow(table, recordId), kind)` never trusts the caller: it re-reads the parent
row (`ICommerceBindingReader.GetParentAsync`) and requires it to exist (`TailParentMissing`, caller quarantines), carry
the tail's binding, sub-product and environment (`TailParentMismatch`), and be a table the kind permits
(`TailKindNotAllowed`). Map (`CommerceTailParents.Allowed`), from spec §8.0 "a refund, dispute, transfer reversal,
debt or set-off-undo on an old order or charge":

| Kind | Parent tables |
|---|---|
| Refund, Dispute | `commerce_payment` (the charge), `commerce_order` |
| TransferReversal | `payout_instruction` (the transfer) |
| Debt | `commerce_refund`, `payout_instruction` (reversal shortfall) |
| SetOffUndo | `commerce_ledger_event` |

## §operations — what a context may do (`CommerceStripeContext.Permits`, `CommerceStripeOperations`)
Every context carries its `Purpose` (NewWork, Row, Tail, Node) and, for tails, `TailKind` and `Parent` (immutable).

| Purpose / kind | Permitted operations |
|---|---|
| NewWork | CreateCheckoutSession, CreatePaymentIntent, CreateConnectedAccount, CreateAccountLink, RetrieveObject |
| Row | CapturePayment, CancelPayment, CreateTransfer, UpdateConnectedAccount, CreateAccountLink, RetrieveObject |
| Tail Refund | CreateRefund, RetrieveObject (on the parent's payment) |
| Tail Dispute | SubmitDisputeEvidence, UploadDisputeFile, RetrieveObject |
| Tail TransferReversal | ReverseTransfer, RetrieveObject |
| Tail Debt, SetOffUndo | RetrieveObject |
| Node | RetrieveObject, ListEvents, RetrieveBalance, ListBalanceTransactions, CreatePayout (`broker.withdraw`) |

## §gateway-wrapper
Later slices build exactly one commerce gateway wrapper. It alone calls `GatewayCredentials()`; its duties are item 3 of
the pre-production list. `ObserveResponseAsync(status, errorCode, responseAccountId)`:
- 403 `account_invalid` -> `ConnectedAccountRejected` for this call, binding's cached check forgotten; circuit untouched.
- other 403 -> `KeyLacksPermission`; circuit untouched.
- 401 on a broker context -> binding's cached check forgotten, then `ConfirmBrokerRejectionAsync`: one platform-scope
  `GET /v1/account` per environment (single-flight; skipped for `CircuitProbeCooldownSeconds` after a passing probe). Only
  a rejected probe opens the circuit (`CredentialsRejected`); otherwise the caller gets `ConnectedAccountRejected`.
  401 on own-keys -> `CredentialsRejected` (partner breaker, Phase 3b).
- 2xx naming another account -> `AccountMismatch`.

## §stripe-errors — classification source
Status and the structured `error.code` only; the message is never read (`CommerceStripeErrors.Classify`). Verified
2026-11-30 against Stripe docs:
- https://docs.stripe.com/api/errors: 401 "No valid API key provided"; 403 "The API key doesn't have permissions to
  perform the request". Documented `error.type` values are `api_error`, `card_error`, `idempotency_error`,
  `invalid_request_error`; there is **no** distinct type or code for a missing restricted-key permission, so a 403 is
  classified by status.
- https://docs.stripe.com/changelog/2016-10-19/insufficient-permissions-throw-403-error: insufficient permissions return
  403 (previously 401).
- https://docs.stripe.com/error-codes `account_invalid`: "The API key can't access the Account specified in the
  Stripe-Account header or the request path ... returned with an HTTP 403 status code ... when the account doesn't exist,
  isn't connected to your platform, or no longer grants your platform access".
So: 401 = key rejected (candidate for the circuit, after the platform probe); 403 + `account_invalid` = connected-account
access; any other 403 = missing permission.

## §cache
`CommerceAccountCheckCache` caches only "this tuple passed the account check": key = (binding id, environment, pinned
account, HMAC-SHA256 of the key under a per-process random salt). No key or context is stored, so it cannot hand one
binding's credentials to another; a rotated key or another binding misses and is probed again. TTL
`AccountCheckCacheSeconds` (600); expired entries are evicted on each insert.

## §key-material
- Broker (0a-i): `Commerce:Stripe:{test|live}:RestrictedKey` (Railway `Commerce__Stripe__test__RestrictedKey`; s8 adds
  empty slots). The slot path is built from the binding's **environment**; a broker `key_refs` may only be absent or
  `{ money: "RestrictedKey" }`, anything else -> `KeyRefInvalid`.
- Broker account id (0a-i): `Commerce:Stripe:{env}:BrokerAccountId`, stand-in for `commerce_claim(kind=broker)` (0a-ii);
  swap `ICommerceBrokerAccountSource`.
- Own-keys: `OwnKeysUnavailableKeySource` refuses. Phase 3b installs its store with `UseCommerceKeySource(source)`,
  which replaces the registration for that mode; two sources for one mode throw when the resolver is composed.
- Webhook secrets: `{Account|Connect}WebhookSecret[Previous]` (`whsec_`), via `BrokerWebhookSecrets`.

## §secrets
Keys live in options and in `StripeCredentials` only for the call. `CommerceStripeContext` exposes them through a
method, overrides `ToString`, and throws on JSON serialisation. Refusals, logs and config failures name paths and
states, never values.

## §node-config — malformed config disables commerce, never the host (decision M2)
One malformed slot in **either** environment (for example only `live`) disables commerce in **both**: fail-closed by
design, so a half-valid config never runs. `AllowNonStripeApiBaseUrl` lives on `CommerceStripeTestOverrides`, a type the
configuration binder never sees; production config cannot unpin the base URL.
The unit rail shares the process, so commerce config never stops boot. `CommerceStripeConfiguration.Current` returns
null when any rule fails (`CommerceStripeNodeOptionsRules`: key prefix per slot — `sk_{environment}_` or `rk_{environment}_`, `whsec_`, `acct_`, a key
needs a broker account, `ApiBaseUrl` = Stripe unless `AllowNonStripeApiBaseUrl`) or binding throws; it never throws.
Then every resolve refuses `Misconfigured` and `BrokerWebhookSecrets` is empty. One critical log line per distinct
failure set, at startup (`CommerceStripeConfigurationAtStartup`) and on config change, naming slot paths only.

## §breaker
`CommerceNodeKeyBreaker` (in-memory, per environment) opens **only** when Stripe rejects the broker key (401/403, not a
permission error). Signature-failure bursts on the broker endpoints raise a critical log and the
`SignatureBurstAlerts` metric only: anyone can send badly signed requests, so a burst must not stop money (review H1).
Gateway-observed 401s open it only via the confirming platform probe (§gateway-wrapper). Recovery: after
`CircuitProbeCooldownSeconds` (60) one resolve may probe the key; success closes the circuit, rejection doubles the wait
up to `CircuitProbeMaxBackoffSeconds` (900). The daily health probe also re-checks through the internal
`ResolveNodeForHealthProbeAsync`; the public interface has no way to force a probe. After a restart
the circuit starts closed; the first rejected call re-opens it. Own-keys trips the partner breaker (Phase 3b).

## §health-probe
`CommerceNodeKeyHealthProbe` / daily `CommerceNodeKeyHealthWorker`: fresh account check of `RestrictedKey`, and of
`RestrictedKeyNext` only if its prefix matches the environment. The 180-day idle limitation has no Stripe read
(unverified); detecting it needs a transfer-capability probe, deferred to the payouts slice.

## §o35a — refunds waiting on credentials
Resolver side only: `CommerceCredentialRefusal.AwaitsCredentials` is true for `KeyNotConfigured`, `CredentialsRejected`,
`KeyCompromised`, `CircuitOpen`, so the refund slice parks the refund in `awaiting_credentials`. The resolver never
resumes anything. The resume rule (find-first by PaymentIntent + idempotency key before any resend; revocation reason
`rotated|leaked`, default `leaked`; operator acknowledgement for `leaked`) is the refunds slice (s9) plus a later reason
column: s3 modelled only `compromised: bool`, which the resolver treats as leaked.

## §architecture
Text scan (`CSharpSource`; the repo has no Roslyn semantic harness). Scope: `Services/Commerce/**`,
`Providers/Stripe/Commerce/**`, `Controllers/Commerce*`, any file whose namespace has a `Commerce` segment, and every
production `global using`. Banned outside this directory: `StripeCredentials`, the options/slot/config types, key-source
types, unit-rail members `CredentialsFor`, `CredentialsForCreate`, `ForEnvironment`, and `SecretKey`, `RestrictedKey`;
literals matching `Commerce:Stripe`, `Commerce__Stripe` or starting `Fiat:`; `"Commerce"` and `"Stripe"` config-piece
literals in one file. The gateway adapter may take `StripeCredentials` and read `SecretKey`, not construct one. A
planted bypass for each case turns the test red. Residual risk and planned control: see the pre-production list.

## Registration
`services.AddCommerceCredentials(configuration)` (the join slice calls it from `Program.cs`). Requires `ISurrealExecutor`
(scoped) and the `stripe` named `HttpClient`.
