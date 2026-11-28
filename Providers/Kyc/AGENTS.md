# KYC provider boundary

The provider advertises availability and flow shape before Azoa writes an active
submission. A configured-but-unavailable adapter fails closed; it never leaves a
pending row that no provider can process.

The manual provider accepts document references only. References must be
absolute HTTPS URLs without credentials, query bearer tokens, fragments, or
loopback hosts. Raw bytes and arbitrary metadata are not accepted through the
tenant contract. Manual approval/rejection remains on the JWT-only `Operator`
surface; a tenant API key can begin/submit but can never self-approve.
It is registered only in the Development host environment. Base/production
configuration selects an unavailable provider, and an explicit production
`Kyc:Provider=manual` still resolves to unavailable until Azoa owns a private
upload lifecycle, malware scanning, retention/deletion, and reviewer operations.

Hosted adapters return non-sensitive session/redirect metadata from `Begin`; no
provider credentials belong in that response. Note that the tenant projection does
NOT omit `ProviderSessionId` — `KycManager.ToSessionStart` copies that field
straight through — so an adapter must place an AZOA-side correlation id there and
keep the vendor's session id server-side. Veriff and the versioned generic adapter
use the same durable admission and authoritative-outcome flow as Identomat.

Provider selection is strict: `manual`, `veriff`, `hosted`/`generic-hosted`,
`identomat` and `didit` are the only registered keys (`Services/Kyc/KycRegisteredAdapters.cs`). Any other `Kyc:Provider` selects
`UnavailableKycProviderService`; it never silently inherits manual review.

## §identomat

`IdentomatKycProviderService` is the first real adapter. It implements both
`IKycProviderService` and the reusable `IHostedSessionProvider` seam, and it
satisfies the lifecycle contract above through `HostedSessionFlow` rather than
re-implementing it (see `Services/HostedSessions/AGENTS.md`).

**Two base URLs is deliberate, not a duplicated setting.** `/begin` and all five
AML screening endpoints live on `external-api.identomat.com` with camelCase
`companyKey`. The authoritative `/result/` fetch lives on the legacy
`widget.identomat.com` host with snake_case `company_key`. They are separate
configured values because they are separate hosts with separate conventions;
collapsing them into one origin breaks one call or the other.

**The callback is an untrusted trigger.** `VerifyCallback` compares the
body-borne `callbackApiKey` in constant time (hash-then-`FixedTimeEquals`, so the
secret's length does not leak either), then returns correlation ONLY. The payload's
own `result` field is named `UntrustedResult` and is never read: a verdict
authenticated by a shared secret in a request body is not an authority. The
`/result/` re-fetch is. A forged callback therefore cannot approve anyone; the worst
it can do is trigger a redundant server-side poll, which the shared request budget
and the endpoint's own rate limit bound.

**`MANUAL_CHECK` is non-terminal, and so is anything unrecognised.** Only
`APPROVED` and `REJECTED` map to a terminal outcome. Every other value — including
vendor states that do not exist yet — is non-terminal, which is the fail-closed
direction: a non-terminal session never reaches the ledger write that opens a value
gate. `MANUAL_CHECK` alone sets `HostedSessionOutcome.IsManualReview` (the KYC review-extension
trigger, `Services/Kyc/AGENTS.md` §Manual review); a missing `result` (the docs define no
undecided shape) and `ADDITIONAL_INFORMATION_REQUESTED` do not.

**The provider session id never leaves the node.** `KycManager.ToSessionStart`
projects `KycSubmission.ProviderSessionId` into the tenant-facing response, so the
adapter puts the AZOA hosted-session Guid in that field. Identomat's parent `id`
and child `additionalSessionId` are persisted on `hosted_session` only. Both are
kept because the callback names one and the authoritative fetch wants the other.

**Capabilities report key NAMES.** `Available` is true only when both origins are
valid HTTPS and all three credentials are present; otherwise
`MissingConfigurationKeys` lists `Kyc__Identomat__*` names. No configured value is
ever interpolated into a capability or error string.

**Present is not configured, for the callback secret.** `CallbackApiKey` is the ONLY
authentication on an anonymous internet-facing endpoint, so it carries the same
32-character floor `KycPersonKeyDeriver` already enforces on the person-key root
secret. `"test"` is present and guessable in a handful of attempts against a 60/60s
rate limit; a presence check would report it as fully configured.

**Origins refuse internal address space.** A vendor origin is operator configuration
rather than attacker input, so this is hardening rather than a boundary — but
`169.254.169.254` is a cloud metadata endpoint, and an adapter that POSTs a company
key at whatever origin it is handed must not be willing to POST it there.

**The callback endpoint answers 202 on every path.** Unconfigured adapter, unreadable
body, rejected secret, unknown session, parked verdict, applied verdict: one status
code, one body. A distinct 503 for "credentials not installed" answers a question
about the node's configuration for any anonymous caller — the same class of oracle
the opaque failure message closes, just spelled in the status line.

**One shared request budget.** Every Identomat call goes through
`IIdentomatHttpTransport`, which is the only egress point. That is what makes the
600 req/min per-IP ceiling enforceable across KYC session calls, AML screening, and
monitoring polls at once — they are one budget, and exceeding it bans the node's IP
for an hour, taking the node's own KYC offline. An observed HTTP 529 opens a
circuit for the configured cooldown.

`GenericHostedKycProviderService` implements the explicit version-one protocol in
`conductor/tracks/platform-stub-closeout_20261015/round2-generic-hosted-protocol.md`.
Fixed endpoints, exact persisted request bytes, permanent idempotency and an
authoritative attempt lookup are required vendor capabilities. Old configurable
session/status paths are removed. Setting credentials alone does not activate the
adapter: protocol version, origins, return URL and callback key ID are required.

Only `MANUAL` submissions may be decided by Azoa operator approve/reject.
External providers decide through authenticated triggers and authoritative refetch. An
expired approval is not verified and expired active submissions can be replaced.
Submission plus document rows are created in one Surreal transaction.

Manual review uses `IKycStore.TryReviewAsync`, a conditional update whose WHERE
clause requires provider `MANUAL`, active status, and unexpired timestamp. Two
reviewers may read the same pending row, but only one transition returns a row;
the loser receives a conflict. No `User.IsVerified` projection is updated—the
submission ledger is the sole authority, so a partial second write cannot split
identity state from the KYC gate.

Begin is an ensure-active operation backed by the same KYC ledger. It persists a
pending attempt with secret-bearing provider correlation kept server-side and
returns only safe flow metadata. An unexpired attempt is resumed; rejection or
expiry allows the node to create the next attempt while the tenant keeps one
stable idempotency key forever. Manual approval is refused until documents have
been atomically attached. Hosted providers persist their request and claim durable
admission before making an external create call.

## Veriff and generic recovery

`HostedProviderAttempt` stores normalized request bytes, digest, profile, policy,
subject, tenant and original origin before any egress. Generic recovery first
looks up the original attempt and replays exactly those bytes under the same key
only on a documented linearizable 404. Return-URL changes do not reconstruct a
different body. Current profile/policy authority is checked before replay, with
the same database attempt/tenant fences as initial creation.

Veriff uses its documented v1 session and decision endpoints, X-AUTH-CLIENT and
HMAC response authentication. Its API does not document permanent create
idempotency or a lookup by AZOA attempt. An ambiguous POST is never repeated.
A signed callback or operator-supplied UUID can trigger an authoritative decision
fetch; terminal decision correlation must match both vendorData and endUserId.
The recovered terminal session uses the original application return URL with an
expired redirect lifetime, because the lost vendor resume URL cannot be invented.
Null/pending decision responses cannot establish lost-session ownership.

Callbacks are bounded strict UTF-8 JSON with duplicate fields rejected. Receipts
store only event identity and body hash. Generic callback key IDs select the
current key or an explicitly retired key with at most 24 hours of grace; a
five-minute timestamp window still applies. First terminal decision identity and
evidence digest are pinned before domain effects. Conflicting terminal evidence
blocks later completion; an already accepted outcome is not silently reversed.
Provider-neutral person keys and the shared AML/one-person gates are preserved.

Configure Veriff with VeriffApiKey, VeriffSharedSecret, VeriffBaseUrl,
VeriffReturnUrl and allowed VeriffRedirectOrigins; register
`/api/kyc/callback/veriff` at the vendor. Generic v1 uses Hosted.ProtocolVersion,
ProviderName, BaseUrl, ApiKey, WebhookSecret, WebhookKeyId, ReturnUrl,
RedirectOrigins and optional bounded RetiredWebhookKeys; callbacks target
`/api/kyc/callback/generic-hosted`. Credentials stay in deployment configuration.
Source implementation and local synthetic HTTP fixtures do not establish vendor
dashboard activation or live verification evidence.

## §F-M1 refusal classification and session deletion (round 4)

`IdentomatHttpTransport` reports a definitive refusal as `HostedSessionFlow.ProviderRefusedCode`:
any 4xx, and 429/529 (529 is the documented one-hour block: "all requests from the blocked IP
will return 529", `.omc/research/identomat-recovery-contract-full-2026-10-15.md` L9-L11). A
refused `/begin` created nothing, so the flow releases the admission. 5xx, timeouts, transport
exceptions and unreadable bodies stay `DependencyUnavailable` (uncertain, quarantined). 429/529
also park the shared budget, so an immediate retry is refused locally and unsent.

`IdentomatSessionDeletion` wraps the documented widget-host `POST /external-api/delete/`
(`company_key`, `session_token`; answers `true` or `{"argumentError":"session-not-found"}`,
`.omc/research/identomat-pending-result-find-2026-10-15.md` L914-L959). It is used only for a
create response that arrives after its admission closed (Services/HostedSessions/AGENTS.md
§recovery). Both the KYC adapter and the KYB provider implement it; the profile-bound KYC
wrapper forwards it.

Dev return URLs: the adapter forwards `general.returnUrl` only when it is public HTTPS, so the
dev compose default is empty (dashboard configuration applies). Set a tunnel URL ending in
`/verify-identity` (KYC) or `/business-verification` (KYB) to exercise redirects (F-M3, D7).

## §didit

`DiditKycProviderService` is a second standalone provider: KYC and AML both through Didit v3, with no
Identomat configuration on the node. It sits on `PreparedHostedKycProvider` like Veriff/generic and
implements `IDeletableHostedSessionProvider` (`DELETE /v3/session/{id}/delete/`, 200 or 404 = deleted).
Source of every wire fact below: `.omc/research/didit-*-2026-11-27.md` (docs.didit.me, fetched that day).

- **Create.** `POST /v3/session/` with `x-api-key`, `Idempotency-Key` = the AZOA attempt id, persisted body
  `{workflow_id, vendor_data: <attempt id>, callback: ReturnUrl}`. Didit returns the first response for the
  same key and body, so `PermanentIdempotency` is true and a lost create is replayed byte-for-byte. The
  response must echo `vendor_data` and `workflow_id`, and `url` must sit on `RedirectOrigins`
  (default `https://verify.didit.me`). `session_token` is never stored.
- **Callback is a trigger.** `POST /api/kyc/callback/didit` (its own action and a 512 KiB bound, because the
  webhook embeds the decision). `X-Signature` = HMAC-SHA256 over the exact raw body is verified, not the
  canonical-JSON `X-Signature-V2`: the controller decodes the raw bytes strictly and never re-serialises,
  so there is no canonicalisation to get wrong. `X-Signature-Previous` and an explicit
  `RetiredWebhookSecret {Secret, RetiredAt, AcceptUntil <= RetiredAt+24h}` cover rotation from either side.
  Both `X-Timestamp` and the signed body `timestamp` must be within 300 s. `environment` must equal
  `ExpectedEnvironment`, and a Production host refuses `ExpectedEnvironment=sandbox` outright (sandbox and
  live share one host; the key alone decides, and key prefixes are not validated). `event_id` is the
  receipt identity through `AdmitCallbackAsync`, so a retry is a processed no-op.
- **Only the decision decides.** `GET /v3/session/{id}/decision/` must echo `session_id`, `vendor_data`
  (= attempt id), `workflow_id` and the expected `environment`. Status mapping:

  | Didit `status` | outcome |
  | :-- | :-- |
  | Not Started, In Progress, Resubmitted, Awaiting User | non-terminal `PENDING` |
  | In Review | non-terminal `IN_REVIEW`, `IsManualReview` (like Identomat `MANUAL_CHECK`) |
  | Approved | terminal approved (subject + AML evidence required) |
  | Declined, Kyc Expired, Expired, Abandoned | terminal not approved |
  | anything else | refused (fail closed) |

- **Subject.** From `id_verifications[0]`. Every `id_verifications` entry must be `Approved`, and
  `liveness_checks` and `face_matches` must be present and `Approved` unless the operator explicitly sets
  `Kyc__Didit__RequireLiveness=false` / `Kyc__Didit__RequireFaceMatch=false` for a document-only workflow.
  Fields: `first_name`, `last_name`, `date_of_birth`, `document_number`,
  `issuing_state` and `nationality`. Didit sends ISO alpha-3; both are mapped to alpha-2
  (`IsoCountryCodes`) because the person key is (document number, issuing state) and Veriff/generic
  already use alpha-2. Case-insensitive; ICAO `D` -> DE and Kosovo `XKX`/`RKS` -> XK. A code naming no single
  country (`XXA`/`XXB`/`XXC`, `UNO`/`UNA`/`UNK`, `EUE`, unassigned) is a TERMINAL refusal
  (`KYC_DOCUMENT_COUNTRY_UNSUPPORTED` on the rejected submission), never a retry loop.
  `expiration_date` becomes `EvidenceValidUntil`. A decision for another `workflow_id` is refused.
- **After approval.** One decision read per callback drives both the identity action and the AML refresh,
  cause-aware and deny-by-default: `Services/Kyc/AGENTS.md` §post-completion.
- **Pinning.** The terminal pin covers the identity verdict only (status, subject, validity). AML is
  screening evidence and is read fresh on each resume (`HostedSessionOutcome.AmlEvidence`), so an
  ongoing-monitoring change cannot wedge a pending approval on a pin conflict.

Configure `Kyc__Didit__ApiKey`, `Kyc__Didit__WebhookSecret`, `Kyc__Didit__WorkflowId`,
`Kyc__Didit__ReturnUrl`, `Kyc__Didit__ExpectedEnvironment` (`live`|`sandbox`), optionally
`Kyc__Didit__BaseUrl` (default `https://verification.didit.me`), `Kyc__Didit__RedirectOrigins__0` and
`Kyc__Didit__RetiredWebhookSecret__{Secret,RetiredAt,AcceptUntil}`. Register
`https://<api-host>/api/kyc/callback/didit` as the Didit webhook destination. AML source rules:
`Services/Kyc/AGENTS.md` §screening-sources.

**Callback rate limit.** `/api/kyc/callback/didit` shares the `kyc-callback` fixed-window limiter
(`RateLimiting:KycCallback:PermitLimit` / `WindowSeconds`, default 60 per 60 s per remote IP, no queue). Every Didit
delivery comes from Didit's addresses, so the whole node shares one partition, and Didit does not retry a 429:
a burst above the limit loses webhooks (pending attempts are recovered by the attempt worker; monitoring news is
not). Raising the limit for this route is an owner decision; the default is unchanged.

## Callback routing

`HostedIdentityCallbackController` maps each route to its adapter explicitly (`veriff`, `generic-hosted`,
`didit`); an unknown segment is acknowledged and dropped, never processed as another adapter. The old
`EndsWith("/veriff") ? "veriff" : "generic-hosted"` ternary would have processed any new route as
generic-hosted. `HostedIdentityRecovery.Resolve` is a dictionary over the registered prepared adapters.
