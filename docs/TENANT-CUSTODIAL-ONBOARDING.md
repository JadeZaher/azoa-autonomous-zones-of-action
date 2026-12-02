# Tenant custodial account and KYC contract

Azoa owns the user, encrypted platform wallet, KYC submission, and KYC
document-reference ledger. A tenant such as ArdaNova keeps only the returned
public ids/address and readiness status. It never receives signing keys, seed
phrases, encrypted custody material, KYC document references, provider payloads,
or reviewer data.

## Authentication and isolation

Use an Azoa tenant API key whose subject is the tenant user id and whose scopes
include `tenant:provision`, `wallet:manage`, `kyc:read`, and `kyc:submit`. The API
never accepts a tenant id in a route or body. Every lookup is scoped to the
authenticated tenant plus its opaque `externalSubject`; another tenant receives
the same not-found result as a missing subject.

### Bootstrap the tenant key

An ordinary user cannot self-issue `tenant:provision`. A JWT-authenticated
Azoa operator creates the first key for an existing tenant user:

```bash
curl -X POST "$AZOA_URL/api/apikey/tenant" \
  -H "Authorization: Bearer $AZOA_OPERATOR_JWT" \
  -H "Content-Type: application/json" \
  -d '{"tenantUserId":"00000000-0000-0000-0000-000000000000","name":"ArdaNova local","expiresInDays":90}'
```

The target id is loaded before creation. The endpoint is `Operator`-policy
only, so API keys cannot call it. It stamps exactly
`tenant:provision,wallet:manage,kyc:read,kyc:submit`, accepts no scope/origin
override, expires in 1–365 days (90 default), disables response caching, and
returns the raw key once. Put that raw value in the tenant secret store; Azoa
persists only its hash/prefix.

## Account lifecycle

- `GET /api/tenant/custodial-accounts/capabilities` reports custody, chain, and
  KYC provider availability.
- `PUT /api/tenant/custodial-accounts/{externalSubject}` requires a stable
  `Idempotency-Key` header and ensures one deterministic user plus one
  deterministic platform wallet on the configured chain.
- `GET /api/tenant/custodial-accounts/{externalSubject}` reports the same
  secret-free state without creating anything.

Creation is create-only. User claim may clear the legacy `OwnerTenantId`
correlation, but a retry resolves the immutable tenant-partitioned user id and
never rewrites the claimed account. The raw idempotency key is SHA-256 hashed in
a tenant-scoped ledger namespace. Reusing one key for another external subject
is rejected; a completed replay refreshes current KYC/readiness state without a
second identity create. Replay also reruns create-only wallet convergence, so an
identity-only completion can add its missing wallet later under the same key
when custody becomes available.

The response carries `tenantId`, canonical `externalSubject`, compatibility
alias `ardanovaUserId`, optional public
`userId`/`walletId`/`walletAddress`, `kycStatus`, `walletReady`, `ready`, and an
optional `unavailableReason`. `ready` means the runtime capabilities are healthy,
the platform wallet has protected custody material, and Azoa's latest KYC status
is `Approved`.

Readiness is intentionally decomposed. `identityReady` means the deterministic
user exists; `kycReady` means the selected provider can accept verification;
`walletReady` means the platform wallet is present and usable under the current
custody mode. Capabilities additionally expose `walletProvisioningReady`.
Aggregate `ready` requires all three plus approved KYC. If production KMS/HSM
custody is not installed, ensure still creates the identity and KYC may proceed;
only wallet creation remains skipped/fail-closed.

Every status also carries who owns the account and the grant the read ran under:

| Field | Values |
|---|---|
| `ownership` | `"custodial"` (still tenant-linked) or `"claimed"` (the person moved it into their own name) |
| `consent` | `"granted"`: a live grant covering `kyc:read` authorized this read |
| `consentScopes` | scopes of that grant (the implied Participation scopes while custodial; the person's own once claimed) |
| `consentExpiresAt` | that grant's expiry, or `null` |

## Verification provenance (testing-only operator attestation)

Every status also carries `verification`, additive and `null` when the subject has no verdict. It holds no
personal data (no documents, names or dates of birth):

| Field | Values |
|---|---|
| `verification.status` | `APPROVED`, `PENDING`, `REJECTED`, `UNDER_REVIEW`, or `UNVERIFIED` (an operator attestation the node is not honouring) |
| `verification.level` | `identity` for an approved verdict, else `null` |
| `verification.source` | `vendor` or `operator-attested` |
| `verification.verifiedAt` / `expiresAt` | when the verdict was made and when it lapses |
| `verification.attestedInTestPosture` | `true` only for an operator attestation the node is honouring right now |

A node operator can mark a member identity-verified, or a tenant business-verified, without the vendor
(`POST /api/operator/users/{userId}/kyc-attestation`, `POST /api/operator/tenants/{tenantId}/kyb-attestation`;
`Services/OperatorAttestation/AGENTS.md`). This is a testing tool: it exists only behind
`Kyc:OperatorAttestation:Enabled=true`, and the node honours an attestation only while it is simulated or on a test
network with no real-value bridging, live fiat or mainnet armed. `kycStatus`, `kycReady`, `ready` and the KYB gate are
computed by the node from that rule, so a partner never decides it: outside a non-real-value posture the attestation is
dropped (`kycReady`/`ready` false, `verification.status` `UNVERIFIED`, `attestedInTestPosture` false). A genuine vendor
verdict always reads `source: "vendor"`; an attestation never replaces or downgrades it. `GET /api/tenant/business-verification`
carries `source` and `attestedInTestPosture` the same way. An attested member needs no tenant KYC provider selection
to pass the value gates, and its status reads `kycReady: true`; wallet readiness and payout-account setup are
unaffected.

## Claimed members

A member may claim their account (`POST /api/user/claim` with the tenant's claim invite). The
claim clears the tenant link and revokes every grant the tenant held, atomically. The member
stays this tenant's member — same `externalSubject`, same user id, same wallet, same KYC — but
the tenant now acts only under scopes the person grants it themselves
(`POST /api/user/consent`, origin `UserExplicit`, e.g. `kyc:read`, `kyc:submit`,
`transfer:sign`, `swap:sign`, `units:issue`).

- **Before the person grants anything**, `GET` and `PUT custodial-accounts/{externalSubject}`
  answer `200` with exactly four fields and nothing else — no ids, wallet, KYC detail or review:

  ```json
  { "ownership": "claimed", "consent": "none", "kycStatus": "Unknown", "ready": false }
  ```

  `consent: "none"` means the person holds no live grant to this tenant at all. Ask them to
  grant access; value routes will answer `403`. `kycStatus` keeps the existing enum spelling.
- **With a live grant that does not cover `kyc:read`**, the same minimal answer says so
  truthfully and adds that grant's scopes (and `consentExpiresAt` when it expires):

  ```json
  { "ownership": "claimed", "consent": "granted", "consentScopes": ["units:issue", "transfer:sign"],
    "kycStatus": "Unknown", "ready": false }
  ```

  `ready` stays `false` and `kycStatus` `Unknown` because the tenant may not see KYC. Value
  routes whose scope is in `consentScopes` are still admitted (each re-checks its own scope);
  ask for `kyc:read` only if you need readiness or KYC detail. When the person holds several
  live grants, `consentScopes` is the first one's (by grant id).
- **With a live grant covering `kyc:read`**, status is the full projection with
  `ownership: "claimed"`, `consent: "granted"`, and readiness exactly as for a custodial
  member. `PUT` never re-provisions or re-bootstraps a claimed member; it reports the
  original wallet. KYC session/submission need `kyc:submit` in the person's grant. Checkout,
  payouts, cash-out, exchange and allocation each check their own signing scope against the
  person's grant, as they always have. An allocation never creates a wallet in a claimed
  member's account: with no wallet for the request it is refused (the preview says so too).
- **Another tenant** gets `404` for the same `externalSubject`, exactly as for a missing member.

### Give up a claimed member's grants

`DELETE /api/tenant/custodial-accounts/{externalSubject}/consent` (custody key,
`tenant:provision`) revokes **every** live grant a **claimed** member gave this tenant
(origin `UserExplicit`), in one transaction with one `consent.revoked` event per grant. Use it,
not `DELETE /api/tenant/consent/provisioned`, when a claimed person asks the tenant to stop:
offboarding closes only the Participation membership and leaves their own grants live.

A member who has **not** claimed is refused with `409` and code `MEMBER_STILL_CUSTODIAL`: end the
tenant's participation with `DELETE /api/tenant/consent/provisioned` instead (revoking only the
implied grant would leave the membership open and the account unreadable to the tenant).

```json
{ "isError": false, "result": {
  "tenantId": "…", "externalSubject": "…", "relinquishedAt": "2026-10-28T12:00:00+00:00",
  "revokedCount": 1, "revokedGrantIds": ["…"] } }
```

`200` with `revokedCount: 0` when nothing was live (safe to repeat); `404` when the subject is
not this tenant's member; `403` when the tenant credential is no longer current; `409` with code
`MEMBER_STILL_CUSTODIAL` as above (do not retry); `409` with code `CONFLICT` when the member's
grants changed during the call (retry the same request).

A `200` lost in transit is not replayed: repeating the call answers `revokedCount: 0`. The
durable record of what was revoked is the per-grant `consent.revoked` webhook events and audit
rows (detail `relinquished by tenant`), not the response.

## KYC lifecycle

- `POST .../{externalSubject}/kyc/session` requires `Idempotency-Key` (16-200
  non-whitespace characters). The key is stable forever for the authenticated
  tenant/external-subject pair and means **ensure an active attempt**. It returns
  either hosted redirect metadata or manual document-reference instructions.
- `POST .../{externalSubject}/kyc/submissions` accepts `{ documents: [...] }`.
  Each document contains `type`, an absolute credential-free HTTPS
  `referenceUrl`, `fileName`, and optional `mimeType`/`fileSizeBytes`.

The tenant response returns only submission id, four-state status, and dates.
Manual approval/rejection remains exclusively on Azoa's JWT-only `Operator`
endpoints. A tenant can never approve its own submission.

`Kyc:SubmissionExpiryDays` controls expiry and is clamped to 1-365 days.
Approvals require an explicit future expiry. Expired, indefinite, retired-policy,
and retired-provider approvals fail the KYC gate and surface as `Rejected` in
the four-state tenant projection. Submission and document-reference rows are
written in one SurrealDB transaction.

Azoa owns attempt sequencing. A retry with the same session key returns the
same unexpired attempt metadata. Once the attempt is rejected or expires, the
same key converges on the next attempt; ArdaNova stores neither an attempt
counter nor a provider session id. A live approval blocks redundant enrollment.
The begin response contains `provider`, flow flags, optional
`verificationUrl`/`expiresAt`, and instructions; never `providerSessionId`.
Begin persists the empty attempt; the first validated submission atomically
attaches its documents, and operator approval is impossible before attachment.

## Provider selection and maturity

| `Kyc:Provider` | Flow | Availability |
|---|---|---|
| `manual` | Validated HTTPS document references plus Azoa operator review | Development only; production-disabled until private upload/review lifecycle exists |
| `veriff` | Vendor-hosted verification | Fail-closed adapter stub; not production-ready |
| `hosted` or `generic-hosted` | Operator-configurable hosted-provider seam | Fail-closed scaffold; not production-ready |
| any other value | None | Unknown-provider service, unavailable by design |

Generic hosted scaffold keys are `Kyc:Hosted:ProviderName`,
`Kyc:Hosted:BaseUrl`, `Kyc:Hosted:ApiKey`, `Kyc:Hosted:WebhookSecret`,
`Kyc:Hosted:SessionPath`, and `Kyc:Hosted:StatusPath`. Environment-variable
forms replace `:` with `__`, for example `Kyc__Hosted__ApiKey`. `BaseUrl` must
be a credential-free non-loopback HTTPS origin, paths must be relative, and
`StatusPath` must contain `{sessionId}`. Secrets belong only in the deploy
secret store.

Every node must also configure a trust profile. Defaults are intentionally
empty, so an available adapter alone cannot authorize value:

| Key | Meaning |
|---|---|
| `Kyc:ApprovalPolicy:PolicyVersion` | Operator-controlled version. Changing it invalidates older attempts and approvals. |
| `Kyc:ApprovalPolicy:AssuranceLevel` | Provider-neutral assurance label the active adapter is reviewed to meet. Exact-match by design. |
| `Kyc:ApprovalPolicy:TrustedProviderKeys` | Allow-list containing the active provider key (`veriff`, or the normalized hosted `ProviderName`). |
| `Kyc:ApprovalPolicy:AllowManualInDevelopment` | Explicit simulator opt-in; `MANUAL` additionally requires Development, `Blockchain:Mode=Simulated`, and real-value bridging disabled. It never satisfies a value-operation KYC gate. |

Environment-variable arrays use numeric segments, for example
`Kyc__ApprovalPolicy__TrustedProviderKeys__0=veriff`. A versioned provenance
envelope is stamped server-side when the attempt begins. Document attachment,
operator approval, tenant readiness, and external-authority KYC gates all
require an exact match with the current provider, policy version, and assurance
level. Manual simulation approvals remain visible as simulation state but never
unlock value operations. Missing legacy provenance fails closed and requires a new attempt.
`KYC_PROVIDER_CHANGED` or `KYC_POLICY_CHANGED` on document submission means the
client must call the session endpoint first; documents are never revalidated
against a different provider on an old attempt.

Even with every hosted key supplied, capabilities remain unavailable. A hosted
adapter is not safe to enable until it implements one durable idempotent attempt,
persists the session before returning a redirect, verifies signed webhook
headers over the raw request body, deduplicates provider event ids, maps the
event to the attempt/user, and CAS-updates terminal status. Likewise the
Veriff adapter is currently a contract stub, not a working integration.

## Deployment gate

Set `CustodialAccounts:Enabled=true` and choose a supported wallet chain. The
only current bootstrap custody mode is
`CustodialAccounts:CustodyMode=DevelopmentOnly`; it is accepted exclusively
when the host environment is `Development`, `Blockchain:Mode=Simulated`, and a
32+ character `AZOA:WalletEncryptionKey` exists. It creates an encrypted
development key but deliberately stores no recovery seed phrase.

Base/production configuration is `CustodyMode=Disabled`. Setting
`CustodyMode=KmsHsm` also reports unavailable today because no production
KMS/HSM adapter is registered. A live or non-development runtime therefore
cannot report tenant custody ready. Implement and review a production custody
adapter before enabling real-value wallet onboarding; do not reinterpret the
config KEK as KMS custody. Identity provisioning and available KYC providers are
independent of this wallet gate.

Base/production KYC configuration is `Kyc:Provider=unavailable` with bounded
30-day submission expiry. `Kyc:Provider=manual` is honored only in Development;
an explicit production override still resolves to unavailable. Development
sessions expire after 30 minutes by default. Production enablement requires an
Azoa-owned private upload lifecycle, content scanning, retention/deletion
policy, and reviewed operator workflow; arbitrary external HTTPS references are
not accepted as production KYC evidence.

Tenant custodial routes are throttled twice: a per-external-subject policy
prevents one user from consuming every request, while a global tenant partition
is the aggregate ceiling across key rotation. External subjects are hashed
before they become limiter keys.

## Baseline checkpoint and next track

This contract is the stopping-point baseline for the generic multi-tenant
operator, KYC, and custodial-account work. It does not claim production custody,
live provider verification, or real-value bridge readiness; those remain
fail-closed as described above.

⚠ **The self-sovereign-vs-tenant-custodial question this section used to leave
open is now RESOLVED, by the owner, as D48** (`conductor/RUNBOOK.md`): the tenant-
custodial mode documented on this page is the one that ships. ArdaNova provisions
its users as tenant-custodial child users under a `tenant:provision` key — which
its code already does — and never holds a key, a seed phrase, or a payment-
provider secret. Compliance policy (uniform KYC, AML screening, the trust
profile) is set by the **operator on the node**, not chosen per tenant (D46). Any
doc still describing this as an open reconciliation between two live models is
describing a question that has already been answered.

The currently active program building on this baseline is
[`ardanova-production-readiness-waves_20260907`](../conductor/tracks/ardanova-production-readiness-waves_20260907/spec.md)
(P0), which takes the chain-first economic loop (D44) — fiat buys the platform
token, spending the platform token funds a project, a project pays out in its
own token, D46's uniform KYC-plus-wallet policy gates every value action — the
rest of the way to a working thesis moment. The earlier-named
[`ardanova-financial-workflow-conformance`](../conductor/tracks/ardanova-financial-workflow-conformance/spec.md)
track remains in flight for the conformance-matrix work below, now scoped against
the D48 tenant-custodial baseline rather than an open question:

- define a versioned Arda Nova↔Azoa contract matrix for account bootstrap, KYC,
  wallet readiness, idempotency, and financial-operation outcomes;
- exercise that matrix through local and CI end-to-end integration coverage;
- expose a clean SDK/API dependency seam that future agents and partner
  applications can consume without reaching into Azoa internals or sharing a
  worktree.


## Linking a member who already has a node account

For a person who already has an account here (instead of claiming the provisioned child). Design and rules:
`Services/Auth/AGENTS.md` section member-link.

1. **Begin.** `PUT .../custodial-accounts/{subject}` then `POST .../custodial-accounts/{subject}/handoff` with
   `{ "deliveryEmail", "returnUrl", "memberLabel" }` (`memberLabel` optional, at most 80 plain characters; it is shown to the
   person as "member "label""). The person opens the emailed link and chooses "I already have an account".
2. **Return.** After the person signs in and approves, the node sends their browser to `returnUrl?link_code=<code>`. Nothing is
   linked yet; the pending link lives 10 minutes. The code is never sent to the tenant by the node.
3. **Confirm.** `POST .../custodial-accounts/{subject}/link/confirm` with `{ "code": "<link_code>" }` (tenant key).
   **Call this only from the signed-in session of the member whose id is `subject`, using the `link_code` from that member's
   own browser return.** That is what stops someone from sending their own handoff URL to a victim and collecting their account.
   Refusals (`409`, `code`): `LINK_CODE_INVALID` (wrong, expired, replayed or other subject; 5 wrong codes void the link),
   `CUSTODIAL_STATE_PRESENT`, `OPERATOR_NOT_LINKABLE`, `SUBJECT_ALREADY_LINKED`, `ACCOUNT_ALREADY_LINKED`, `ACCOUNT_NOT_LINKABLE`.
4. **Read.** `GET .../custodial-accounts/{subject}` now returns the person's id as `userId` (use it as the avatar id) with
   `ownership: "claimed"` and the granted scopes. `DELETE .../custodial-accounts/{subject}/consent` ends the link; the person
   keeps their account. A new handoff can link again. A handoff for a subject that is already linked is `409 SUBJECT_ALREADY_LINKED`.
