---
type: design-note
track_id: marketplace-commerce_20261128
status: superseded
superseded_by: spec.md revision 4 (O27 / D58), §8.0 and §8.5-§8.9
---

# Bring your own Stripe account (follow-on track starting point)

**Superseded 2026-11-29 by [`spec.md`](spec.md) revision 4 (O27 / D58).** Own-keys mode is now in this track,
not a follow-on; the design below was folded into spec §8.5 (key hierarchy), §8.6 (keys, registration,
rotation, idle key, GC0), §8.7 (tenant webhook endpoints and routing), §8.8 (circuit breaker) and §8.9 (mode
switching), and reconciled with revision 3. Where the two disagree, the spec wins; notably, the claim below
that Stripe treats `webhook_write` as administrative is corrected in spec §8.6. Kept unchanged below as
history.

Deferred by D57 (2026-11-28): first-party products run on the Escherbridge broker account; **outside
ventures deployed by OverseasGenAI bring their own Stripe account and stay their own merchant of record**.
That mode is a later follow-on track, `commerce-byo-stripe-account`. **Trigger:** the first outside venture
is ready to take payments.

The text below is the design from spec revision 2 (2026-11-28), kept verbatim as that track's starting
point. Section numbers refer to revision 2. It has had one adversarial sweep (critic, security, Stripe
fact-check); re-verify the Stripe facts before building.

### 7.4 Circuit breaker

`commerce_tenant.circuit` (`closed|open|half_open`, reason, since). Opens on: Stripe 401/403 with the money
key, `account.application.deauthorized`, the tenant platform account restricted (`account.updated`
requirements past due / charges disabled), or the idle-key limitation (§8.2). While open, workers skip the
tenant (no retry storm), webhooks are still stored but not dispatched (2xx), and the tenant admin and node
operator are alerted. A payee-level equivalent: a restricted payee account fails its instruction, the
amount returns to payable (the `transferred` event is never written), and the payee goes on hold.


## 8. Credentials and webhooks

### 8.1 Key hierarchy (`CommerceSecretProtector`)

Not `WalletEncryptionKey`. Envelope encryption: each secret row gets a fresh 256-bit data key (AES-GCM);
the data key is wrapped by a **commerce key-encryption key (KEK)** identified by `kek_id` + version stored on
the row. Associated data = `tenant_id|environment|revision|purpose` (purposes `stripe-rk-onboarding`,
`stripe-rk-money`, `whsec`), so a ciphertext moved to another row or purpose fails authentication.

What "KMS" means on Railway, honestly: Railway has no KMS. Options: (1) a cloud KMS (AWS KMS / GCP KMS)
called over the network to wrap/unwrap data keys — key never leaves the KMS, costs a cloud account, IAM
credential and a network dependency on every resolve; (2) HashiCorp Vault transit — same property, plus a
service to run; (3) a **dedicated, versioned KEK in a Railway sealed variable** (`Commerce__Kek__v1`,
`Commerce__Kek__Active=v1`), distinct from every other secret. **Chosen: (3) for v1**, behind an `IKeyWrapper`
seam so (1) can replace it under D27/D36 without data migration (re-wrap only). It keeps the key out of the
database and out of the wallet key's blast radius (DB dump + `WalletEncryptionKey` no longer yields Stripe
keys). It does **not** protect against a full compromise of the API process or Railway project; that is a
stated residual risk, and the trigger for option (1) is the first tenant past the `established` tier.

Only the in-process resolver decrypts; no reveal route, no admin route. KEK rotation: add v2, re-wrap data
keys in a worker, retire v1. Tests: wallet key cannot decrypt a commerce row and vice versa; a row copied to
another tenant fails; after KEK rotation existing credentials still resolve and pay.

### 8.2 Restricted keys

**Two keys per tenant per environment** (tenant creates them in its Dashboard and pastes them; Stripe shows
a restricted key only once):
- **Onboarding key:** Accounts write, Account Links write; read Accounts.
- **Money key:** Checkout Sessions, PaymentIntents, Refunds, Transfers, Transfer Reversals write; Disputes
  write (evidence; file-upload permission name unverified — Phase 2 checks it); read Balance, Charges,
  Events, Payouts, Tax Calculations.
- Neither key has `webhook_write` (Stripe treats it as administrative); no Billing write.
- The documented minimum if a tenant refuses two keys: one key, with the onboarding permissions disabled
  after payees are onboarded, recorded as a GC1 exception.
- **Never tag the key as an autonomous agent key** (Stripe would put payouts/refunds under approval rules).

Registration: refuse `sk_`; key prefix must match `environment` (`rk_test_`/`rk_live_`) at registration and
on every resolve; call `GET /v1/account`, pin `stripe_account_id`; **global unique `(environment,
stripe_account_id)` over non-revoked credentials** (one Stripe account, one tenant); node operator compares
the account business profile with the approved KYB entity before GC1. Every Stripe response's account is
checked against the pin, failing closed. The resolver takes `(tenantId, environment)` from the command's
durable row, never ambient state; no client caching across tenants.

Rotation: register revision N+1 -> verify -> **refuse unless its account equals the pinned account** -> N
`retiring` -> after the window `revoked`, ciphertext wiped. In-flight claims are unaffected (keys are
per account, not per API key).

Idle limitation: Stripe may limit a key unused for transfers/payouts for 180 days. A health check
(`GET /v1/balance` plus a capability probe) runs daily; failure opens the circuit (§7.4) and tells the
tenant to restore access in the Dashboard.

### 8.3 Redaction and leak sentinel

`TenantStripeCredentials.ToString()` is redacted; HTTP-client request logging is banned on the Stripe named
client (architecture test); value-pattern redaction (§3.3d) covers `rk_`, `sk_`, `whsec_` and PaymentIntent
`client_secret`. Sentinel test: run the Phase 0a slice with `rk_test_SENTINEL…`, inject a Surreal failure
during registration and a Stripe 401, then grep every sink (structured logs, `logs/exceptions/*.jsonl`,
problem details, spans, inbox `raw_body`, audit rows): zero hits.

### 8.4 Webhook endpoints

The tenant creates endpoints **in its Dashboard** and pastes the signing secret (no `webhook_write`). Two per
tenant per environment: account events and Connect events, both at `POST
/api/commerce/webhooks/stripe/{endpointId}` (`endpointId` random; constant-time lookup). Stripe allows at
most **16 endpoints per account**; the tenant's own and Glitxz's legacy endpoints count. Secret rotation is
create-new / delete-old (Dashboard "roll" also works and yields two `v1` signatures for up to 7 days); the
endpoint row holds current + previous secret with an expiry.

### 8.5 Webhook routing

1. Unknown or disabled `endpointId` -> 404. Known, secret unconfigured -> 500.
2. Verify with **that endpoint's** secret only.
3. **Wrong mode:** a live endpoint also receives test events. `livemode` != endpoint environment -> store
   as `ignored_wrong_mode`, 2xx, **no alarm**.
4. `event.account` (Connect) must be a payee of the same tenant **and** the re-fetched object's owning
   account must match the pin; else `rejected_cross_tenant`, 2xx, alert.
5. Inbox unique `(tenant_id, environment, stripe_event_id)`; duplicate = 2xx no-op. Rate limit partitioned
   by `endpointId`.
6. Ordering never assumed: re-fetch with the money key; monotone CAS transitions.
7. Inquiries: `charge.dispute.created` with a `warning_*` status does not reverse earnings (§9.4).
8. **Reconciler:** lists `GET /v1/events` since the per-tenant cursor **and** per connected account with
   `Stripe-Account` (platform listing excludes connected-account events). Events are retrievable for 30
   days: a cursor older than 25 days triggers a full find-first sweep over open claims instead of events.
   Never creates from an event.
9. Operator replay route re-dispatches a stored event.

The unit-rail endpoint `/api/fiat/webhook/stripe` is untouched.


- **GC0 Third-party operation (unverified legal question).** "Confirm with Stripe support and counsel
  before GC-live" that a third party (AZOA) may operate a tenant's Stripe account, including Connect
  transfers to the tenant's connected accounts, with tenant-created restricted keys. Stripe's Services
  Agreement allows use by the user's "authorized representatives" and documents restricted keys for third
  parties, but nothing found permits or forbids this for Connect money movement. **Fallback if the answer is
  no:** AZOA becomes a **Stripe App** installed by each tenant (OAuth 2.0, Accounts v1), with the same key
  split expressed as App permissions; if Apps may not create Connect transfers, the tenant's own finance user
  sends each approved batch from AZOA's digest through an App-hosted confirm action, and AZOA reconciles by
  find-first. Credentials, ledger and webhooks are unchanged in either fallback. Counsel also confirms the
  14-days-after-delivery hold is a precondition-based hold Stripe accepts.
