# Authentication services

Wallet authentication accepts canonical Algorand, EIP-191 Ethereum and raw-message Solana proofs. Domain messages bind issuer, audience, canonical chain/address, nonce and exact millisecond UTC expiry. EVM signatures require canonical low-s secp256k1 values and recover to the requested identity; Solana base58 case is never folded.

`WalletAuthIdentityMigrationService` owns the monotonic persisted `v1` readiness gate. Missing is closed. Bounded ordered pages select auth-bound users with an absent/non-current `AuthIdentityVersion`, avoiding unsupported string record-ID comparisons. Each canonicalization and progress marker is committed with the live migration lease and exact original binding/tenant/watermark. A final transaction locks that lease and verifies the remaining workset is empty before publishing Ready. Ordinary binding writers cannot pass the gate before Ready, and Ready is never automatically reset.

Canonical collisions never grant access or choose an account. The private operator diagnosis includes fingerprints for every canonical-equivalent owner, collected in bounded pages while binding writes/deletes are gated. An operator may clear any diagnosed binding using the exact diagnostic fingerprint, migration version and an audit reason; repair atomically clears that binding, retains the audit and reopens migration. Stale diagnoses cannot clear newer identity authority. Unrelated profile data is preserved. Failed workers leave a durable lease which expires for bounded restart; infrastructure failures are logged only at the worker boundary.

The small raw transaction guards exist solely to atomically fence migration/user mutation, operator repair/audit and the readiness proof. Ordinary reads, admission and mutations use typed Surreal builders. Typed UPDATE ONLY returns one object or NONE, so its transactional assertion checks absent results rather than treating the object as an array.

Generic user profile saves preserve credentials, role and tenant authority. Wallet/claim changes use a dedicated observed-authority CAS; role assignment uses its own expected-role CAS; logout advances the watermark monotonically. A password claim clears any old wallet; a wallet claim replaces the prior password with an unguessable hash. This closes retained tenant credential access after ownership is severed.

## §claim-invites

`POST api/user/claim-invite` lets a tenant start the hand-over of a member account it provisioned. The
member, not the tenant, must end up holding the credential: a tenant that saw the raw token could
claim the account with a password it chose, log in as the person and grant itself `transfer:sign`.
Three rules close that (P5-19, track N1 of claim-and-consent):

- **Stored hashed.** `WalletAuthManager.CreateClaimInviteAsync` mints the token in memory and persists
  only `OpaqueTokenDigest.Compute(token)` (Helpers/AGENTS.md §opaque-token-digest). `ClaimAsync` looks the
  invite up by that digest, then `OpaqueTokenDigest.Matches` decides in constant time; legacy plaintext
  rows are refused. `SurrealWalletAuthClaimTokenStore` refuses to create or look up a non-digest value,
  and `SurrealUserStore.TryClaimAuthenticationAsync` refuses a non-digest invite, so no layer can
  quietly reintroduce plaintext. The Surreal column keeps its name `token` and its schema golden is
  unchanged (the stored value is still a non-empty string), which avoids a compatibility baseline +
  forward migration; its `[SurrealNote]` still says "short-TTL" and should be refreshed with the next
  real schema change to `wallet_auth_claim_token`.
- **Never returned to the tenant.** The response omits `claimToken` unless
  `Tenant:ClaimInvites:ReturnTokenToTenant` is true, which only `appsettings.IntegrationTest.json` sets
  (the HTTP flow tests drive the member side with it; `ClaimInviteOptionsTests` fails if any other
  committed appsettings file turns it on). Until member delivery (email link + hosted claim page) lands,
  a production invite is minted but undeliverable — that is intended: no delivery beats delivery to the
  wrong party.
- **Configurable lifetime.** `Tenant:ClaimInvites:Lifetime`, default 72 h (`3.00:00:00`), positive and at
  most 7 days. `ClaimInviteOptions` is a singleton bound from the final configuration and resolved once
  right after `builder.Build()`, so a bad value stops the boot with a message naming the key. Beware the
  .NET `TimeSpan` grammar: `72:00:00` parses as **72 days** (the first field overflows into days), so it
  is refused; write `3.00:00:00`.

Single-use and target binding are unchanged: `ClaimAsync` requires a live, unconsumed invite for the
exact `targetUserId`, and the claim transaction in `SurrealUserStore` consumes it (`consumed_at = NONE`
CAS) together with the ownership sever and consent revocations.

## Member handoff

Tenant handoffs default OFF (`Tenant:ClaimInvites:Enabled`). Enable only with an HTTPS hosted
origin and explicit allowed return origins. Returns are exactly `/portfolio/withdraw`, no
query, fragment, userinfo or arbitrary destination. Staging/Production also require explicit
`StubDeliveryAcknowledged`: no email provider is contacted. `IOutboundEmailSender` prepares
a DataProtection-protected message for the transactional delivery record. Only recent node
operators (RecoveryOperate) can read/decrypt it. No raw token appears in tenant responses,
application logs or database statement parameters. The delivery email is tenant-asserted;
identity re-check before claim remains the accepted P5-21 residual risk.

The descriptor fixes the correlated target, tenant, five scopes, 12-calendar-month grant
expiry, return and consent command ID. Resend compares immutable terms and recipient digest,
retires all live invitations under the same user-write fence, and replaces the encrypted
message. A concurrent claim either wins first or consumes the replacement; it cannot keep
an earlier invitation live. Mint/resend use the financial rate limiter. Resend has a one-minute
per-descriptor cooldown and retains the original expiry; an expired request needs a new one.

Claim never grants consent. Approval CASes pending to approving (decline CASes pending to
declined); after approving, retry only the same command or withdraw it through the durable consent lifecycle. The grant transaction re-locks the
exact descriptor/version/status/expiry and the claimed user's current auth watermark. The
shared login issuer signs `auth_cut` with the exact persisted cut; approval compares that proof
to the current credential watermark, without the generic JWT whole-second grace. An older
login from the same wall-clock second cannot approve. Response loss retries the same request ID,
which replays the original immutable grant receipt. Declining an ambiguous approval first writes a command tombstone or revokes the original admitted grant; it never clears local state on a failed read. Already-claimed members receive the consent
only flow. A declined/expired request needs a new tenant request; it never grants implicitly.

## §member-link

A person who already has a node account links it to the tenant's member through the same handoff, in two phases
(`MemberLinkService`; person routes `api/user/handoffs/link/sign-in`, `{id}/link/approve`, `{id}/link/decline`; tenant
route `POST api/tenant/custodial-accounts/{subject}/link/confirm`). The tenant begins the handoff as before (it provisions
the child, `POST .../handoff`, optional `memberLabel`); the page offers "I already have an account". Nothing is ever
matched by email or username.

**Why two phases (consent phishing).** A handoff URL plus a fresh login alone would let attacker A, who controls partner
member S_A, send his URL to victim V; V signs in and approves and A's tenant session would gain V's account. So approval
only writes a PENDING link; the tenant must confirm with a one-time code that returns only in the approving person's own
browser. **Partner contract:** call `confirm` ONLY from the signed-in session of the member whose id is `externalSubject`,
taking `link_code` from that member's own browser return (`<returnUrl>?link_code=...`). V's browser carries the code back,
A never sees it, and V's partner session is not S_A, so the partner refuses to confirm for S_A.

- **Partner flow.** begin (`POST .../handoff`, `memberLabel` optional) -> person signs in and approves on the node page ->
  node returns the person to the allowed return path with `link_code` -> partner (member's session) calls
  `POST .../link/confirm {"code"}` -> partner reads `GET .../custodial-accounts/{subject}`: `userId` is now the person's id
  (bind it as the avatar id). Codes live 10 minutes (database clock), are stored as a digest, are single use, and after 5
  wrong codes the pending link is void. An unconfirmed link lapses on its own and leaves the
  subject and child as before; a new handoff for the subject supersedes it.
- **Tables.** `tenant_member_link`: pending rows have `confirmed_at` none and `retire_key` = own id (no unique slot, resolve
  nowhere); confirm sets `confirmed_at`, clears `retire_key` (the unique indexes `(tenant, subject, retire_key)` and
  `(tenant, user, retire_key)` then bind live rows only) and flags `child_retired_by_link`. `tenant_member_link_audit` is
  append-only (pending, created, refused + reason code, declined, retired, sign_in_failed). `tenant_member_link_throttle`
  holds compare-and-set attempt counters. All new tables: no baseline, no migration.
- **Resolution.** `TenantMemberLinkReads` reads only confirmed, unretired links. `TenantManager.ResolveChildAsync` /
  `ProvisionChildAsync` and `TenantCustodialAuthorityFence` (kind `Linked`) consult it first; the retired child never
  resolves for a linked subject. `Linked` reuses the `Claimed` paths: status read (`kyc:read`), KYC session and submission
  and hosted KYC (`kyc:submit`) all require a live UserExplicit grant covering the scope (`CaptureLinkedAsync` filters by
  scope); value routes still go through `TenantConsentGate` with the person's own grants. Every operation re-checks the person
  (`IsEligiblePersonAsync`: active, `dapp:user`, not the operator, never tenant-correlated, no tenant key or children); one that
  fails retires the link and audits `LINKED_PERSON_INELIGIBLE` once.
- **Approve (phase one)**: one transaction under the person's fresh credential (`ApprovePendingAsync`): handoff
  compare-and-set `pending -> approved`, person re-lock (active, no owner, no tenant correlation, role, watermark), pending
  link + audit. No grant, child untouched, invite not spent. The credential witness is stored on the row.
- **Confirm (phase two)**: `ConfirmAsync` finds pending unexpired links for exactly (tenant, subject), matches the code
  digest in constant time, re-runs `EvaluateAsync`, then `GrantLinkedHandoffAsync` runs the grant transaction under the stored
  approval authority with `ConfirmStatements`: link compare-and-set on the digest, expiry on database time, person re-lock,
  tenant-owner re-check, child retire, invite spent, audit.
- **Rules (`EvaluateAsync`).** Fresh login within 5 minutes (`REAUTH_REQUIRED`); handoff issued within 30 minutes
  (`HANDOFF_TOO_OLD`; the claim path keeps its lifetime); one-to-one (`SUBJECT_ALREADY_LINKED`, `ACCOUNT_ALREADY_LINKED`);
  an account already correlated to this tenant under any subject is `ACCOUNT_ALREADY_LINKED`, one correlated to another
  tenant is `ACCOUNT_NOT_LINKABLE` (a tenant-origin account has custody history with its tenant; refused until a use case
  proves otherwise; the guard is `ExternalUserId == null` inside both transactions); `OPERATOR_NOT_LINKABLE`;
  `CUSTODIAL_STATE_PRESENT` unless the child is empty; single-use handoff; decline spends the handoff.
- **Empty child.** Unclaimed, still owned by this tenant, active, no `on_ramp_lot`, `fiat_payout`,
  `fiat_payout_request_fence`, `hold_ledger`, `hold_command` or `nft_ownership` row, and every wallet reads zero native and zero
  token balance on chain (unreadable counts as holding). Zero is judged by
  `MemberLinkService.IsZeroAmount` on the provider's own format (integer base units, or fixed-point `0.000000` for Algorand and
  `0.000000000` for Solana; a parse that fails is never zero). Parsing those fixed-point strings as integers once refused every
  real Algorand/Solana child, so nobody who began a handoff could link. Retiring the child writes a `retired` audit row
  (user = child, reason `CHILD_RETIRED_UNUSED`) in the confirm transaction; the child row stays, inactive, and its data is not deleted. A child holding anything needs an operator merge (out of scope).
- **Throttle.** No per-account lockout exists. Each link sign-in first consumes, by compare-and-set, one attempt from its
  handoff (5) and one from the digest of the submitted identifier across handoffs (10 per 15 minutes); `HANDOFF_ATTEMPTS_EXCEEDED`, 429.
- **Unlink.** `DELETE .../consent` revokes the person's grants and retires the link in one transaction. A later handoff restores
  the empty child only if the link row records that the link retired it (`child_retired_by_link`). The node has no marker that
  tells a later operator deactivation of the already-inactive child apart, so an operator who wants the subject kept dead should
  keep a live link or revoke the tenant, not rely on deactivating the retired child.
- **Residual.** Chain balances are read before the transaction; the child retire (which fails any concurrent custody fence) is
  the backstop. Linked members report `ownership: claimed`.

## §email

`Email:Provider` = `stub` (default) | `resend` (`EmailOptions.FromConfiguration`, resolved at boot: resend without `Resend:ApiKey` or a
valid `From`, or an unknown provider, refuses to start). `IOutboundEmailSender` keeps `Prepare/Read` (the protected message used by the
member-handoff delivery row) and adds `SendAsync`; the stub returns `NotSent`. `ResendEmailSender` POSTs `/emails` over the named
`azoa-resend` HttpClient (timeout from config) with `Idempotency-Key = azoa-<kind>-<message id>`, retries 429/409/5xx/timeouts with
doubling backoff (default 3 attempts) and returns a typed `EmailDispatchResult`; it never logs bodies, codes or full addresses.

`OutboundMailService` is the one caller seam: with a real provider it writes the `email_outbox` row (protected REDACTED body, masked
recipient) BEFORE the send and completes it with provider id/status/attempts after; with the stub it does nothing. Callers: invitation
create (message id = invitation id), `OidcEmailProofService.StartAsync` (fresh id per code; a failed send returns false) and
`MemberHandoffService.IssueAsync` (message id = hash of request id + row version). Redaction lives in `EmailTemplates` so the
plaintext and its redacted twin are built together. The `email` health check reports configuration only; probing Resend on every
`/health` would couple liveness to a third party.
