---
type: doc
scope: Services/PlatformInvitations
---

# Services/PlatformInvitations — invite-driven onboarding and invite verification

## §mode

`Registration:Mode` (`SelfRegistrationPolicy.ModeOf`, `Managers/UserManager.cs`) = `Open` | `InviteOnly` | `Closed`.

- Unset: the legacy switches decide (`Registration:Enabled` + Production `AllowPublicSelfServiceInProduction`): allowed → Open, else Closed. Existing behaviour and tests are unchanged.
- `Registration:Enabled=false` (or unparseable) is the kill switch: Closed whatever Mode says. An unparseable Mode is Closed.
- `Open` in Production without the acknowledgement reads as `InviteOnly`. `appsettings.Production.json` sets `InviteOnly`.
- `IsAllowed` now means "Open" (no invitation needed). The OIDC client-scoped signup keeps its own rule (`IsClientScopedAllowed`).

All three account-creation paths ask `ModeOf`: `UserManager.RegisterAsync` (`inviteToken` in the body), `WalletAuthManager.VerifyAsync`
first sign-in (`inviteToken` in the verify body), `ExternalLoginService` first sign-in (`POST /auth/oauth/{provider}/start` form field `inviteToken`,
carried in the encrypted OAuth state as `azoa.inviteToken`). Closed → `SELF_REGISTRATION_DISABLED`; InviteOnly without a token →
403 `INVITATION_REQUIRED`; a presented token that is unknown/expired/used/revoked/wrong-kind/wrong-email → 403 `INVITATION_INVALID`
(OAuth: redirect `error=invitation_required|invitation_invalid`). A token presented on an Open node is still validated and spent.
Already-bound wallets/providers always sign in.

## §tokens

32 random bytes base64url (`Crypto.GenerateNonce`, 256 bits); stored only as the `OpaqueTokenDigest` v1 hash (UNIQUE index);
compared with `Matches` (constant time). Lifetime default 168 h, max 720 h. `expired` is derived at read time from a pending row.

## §email-binding

The bound address is stored lower-invariant. The anonymous preview returns only `emailBound` and a masked `emailHint`
(`a***@e******.test`); operators (authenticated) see the full address. Registration must present the full address (trimmed,
case-insensitive; OAuth compares the provider-asserted email; a wallet proves none, so it can never spend an email-bound
invitation); a mismatch is `INVITATION_INVALID` without spending the token, and `POST /api/user/register` carries the `financial`
limiter so the address cannot be brute-forced. A typed or provider-asserted address is not proof, so an email-bound acceptance
creates the account with the default role and a `platform_invite_attestation` row with `awaiting_email_proof = true` (and
`grants_verification` = the invitation's `verified`). The existing AZOA mailbox proof (`POST connect/account/email-proof/confirm`)
calls `ApplyEmailProofAsync` on success; when the proven address is the bound one it flips the row (CAS), raises the user to
`dapp:developer` and chains `invite.attestation_granted`. OAuth users carry synthetic emails, so their withheld grants stay withheld
(ExternalIdentity exposes no provider `email_verified` flag to short-circuit it). With `Email:Provider=resend` the code is mailed and
the invite link is emailed on create (`EmailInviteAsync`; see `Services/Auth/AGENTS.md` §email); with the stub the proof completes only
where codes are readable (Development logs).

## §permissions

`invites.manage` admits the routes; it is not authority on its own. A named admin additionally needs `kyc.decide` for a verified
builder invitation and for revoking an invite attestation, and `admins.manage` plus no escalation (`NodeAdminInvariants.Escalates`,
the check `POST /api/node-admin/admins` uses) for a node-admin invitation. Refusals are 403 `ESCALATION_REFUSED`. The legacy
operator is unrestricted, as for operator attestations.

## §storage

`SurrealPlatformInvitationStore` lives here (not `Providers/Stores/Surreal`) for the same reason as `SurrealNodeAdminStore`: its one
transaction composer needs `BEGIN`/`COMMIT` literals. Atomic consume (no double-spend):

- dapp-builder: `BEGIN; LET $_invite_consume = (UPDATE ONLY platform_invitation:<id> SET status='accepted' … WHERE status='pending'
  AND token_hash=… AND expires_at > now); IF NONE → THROW PLATFORM_INVITATION_SPENT; CREATE user; [CREATE platform_invite_attestation];
  COMMIT`. A UNIQUE collision (email/username/wallet) rolls the spend back, so a refused registration never burns the token.
- node-admin: the same CAS is the first mutation of `SurrealNodeAdminStore.CommitAsync` alongside the admin row and its enrollment
  (`NodeAdminManager.CreateInvitedAdminAsync`).

## §gate

`platform_invite_attestation` (id = user id) is a verification source distinct from the testing-only operator attestation.
`KycGateService.RequireCoreAsync`: vendor approval (decided by its AML answer) → operator attestation → invite attestation, which is
honoured in EVERY posture but never when the latest vendor verdict is REJECTED and never under an AML hold (`AmlHoldGuard`).
`GetKycStatusCoreAsync` mirrors it; `GET /api/kyc/status/summary` reports `source: "invitation"` (first-party reads only) and runs the
same `AmlHoldGuard` as the gate for both attestation sources: under a hold it reports `isVerified: false`, `amlHold: true`, so the
summary never claims a pass every value route refuses. `User.IsVerified` is never set.

Lineage: the attestation is a statement about the PERSON by the node operator, keyed by user id only, so it applies in every tenant
KYC lineage; `IsUsableAsync(userId, tenantId)` uses the tenant only for the REJECTED-verdict exception, and the AML guard reads the
tenant and node scopes. Every KYC gate entry point reaches `RequireCoreAsync` (directly, or via `IValueAccessService` /
`RiskHoldValueGate`), so there is one evaluation; `InviteVerifiedFungibleCreationFlowTests` drives fungible creation with a
self-issued API key.
Revoke (`POST /api/operator/users/{userId}/invite-attestation/revoke`) sets `revoked_at`; gates fall back to vendor KYC.

## §audit

Rows in the hash-chained `node_admin_audit` (`NodeAdminAuditLog`): `invite.created`, `invite.revoked`, `invite.accepted`,
`invite.attestation_granted` (actor = inviting operator, the attester) and `invite.attestation_revoked` (actor = revoker). The revoke
row is appended BEFORE the change (audit down → 503 `AUDIT_UNAVAILABLE`, nothing changed). Grant/accept rows are appended after the
commit; an outage there logs Critical `PlatformInvitationAuditUnavailable` rather than undoing a created account.

## §routes

Operator (policy `Operator`; node admins need `invites.manage`, writes need recent login): `POST|GET /api/operator/invitations`,
`POST /api/operator/invitations/{id}/revoke` (accepted → revoked never deletes the account or its attestation),
`POST /api/operator/users/{userId}/invite-attestation/revoke`. Bodies are bare JSON (contract), errors `{code, message}`.
Anonymous: `POST /api/invitations/preview` with JSON `{token}` (never a query string; financial limiter; 404 `INVITATION_INVALID` for every failure),
`POST /api/invitations/node-admin/accept` (operator-login limiter) → 201 with the `enroll/start` envelope.

`invites.manage` is in node-owner (all), governance and operations; root (people-only, M3) does not hold it. A named admin can only
invite into a role whose permissions it holds (no escalation). Allowed roles: any `built_in` role in the live registry except
`node-owner` (so a later built-in such as `custody-operator` is accepted without code changes).

Node-admin acceptance reuses the existing enrolment: pending admin (created_by = inviter) → `enroll/start` binds the public key and
returns the TOTP provisioning → the invitee completes with `POST /api/node-admin/enroll/complete {enrollmentId, totp, signature}`
(signature = Ed25519 over `azoa-node-admin/v1\nenroll\n<audience>\n<enrollmentId>`, base64url unpadded) → an admin activates the
fingerprint (`POST /api/node-admin/admins/{id}/activate`). Username is derived: email local part (or name) slug + 6 hex.

## §token-logging

`inviteUrl` is `{base}/invite#{token}`: the fragment is never sent to a server, so the SPA reads it client-side and POSTs it to
`/api/invitations/preview` / the register body. Nothing in `Services/PlatformInvitations` logs, audits or throws the raw token
(only the invitation id). OAuth start is closed too: an invited sign-in is `POST /auth/oauth/{provider}/start` with a form body (`ExternalAuthController.StartWithInvite`), the frontend submits it as a hidden top-level form (`beginProviderSignIn`), and the GET start no longer binds `inviteToken` at all. The token now never appears in a URL sent to a server.

`verified` on create is an explicit opt-in (absent = false); a named admin needs `kyc.decide` whenever it is true, the legacy
operator (no permission set) is unchecked but must send it. §gate: the invite attestation is usable only while the user's newest
decisive vendor verdict (APPROVED or REJECTED by stored status, same tenant lineage) is not REJECTED
(`PlatformInvitationService.IsUsableAsync`), so a new PENDING/abandoned attempt or expiry mapping never lifts a rejection.
Node-admin accept validates the key (format, not the root key, not already registered) before the invitation is spent.

## §policy-endpoint

`GET /api/registration/policy` → `{"mode":"Open"|"InviteOnly"|"Closed"}` (`SelfRegistrationPolicy.ModeOf`; anonymous, `Cache-Control: public, max-age=60`, global
limiter, no user data). `/register` asks it first: InviteOnly without `#invite=` shows "Registration is by invitation" and no form; Closed shows
"Registration is closed"; an unreadable answer falls back to the form, whose 403 handling stays.

## §awaiting-email-proof

`GET /api/kyc/status/summary` carries `awaitingEmailProof` (first-party only): true while the caller's invite attestation is unrevoked and
`awaiting_email_proof`. The dashboard layout sends `/overview` to `/confirm-email` on it (register, OAuth and sign-in all land on `/overview`), so the
destination depends on account state, not on the page they came from. "Do this later" sets a session flag so `/overview` stops redirecting.

## §activation-available

A node-admin enrolment is activated by root (`NodeAdmin:RootPublicKeys`) or an active admin holding `admins.manage`. The create response (node-admin only)
and the list carry `activationAvailable`, false when neither exists (`NodeAdminManager.ActivationAvailableAsync`). Who may create invites is unchanged; the console
shows "No admin can activate this yet: the node has no root key." on the form and the pending row.

## §deferred

- A failure in `enroll/start` after the commit (e.g. the key is already registered to another admin) leaves a pending admin with a
  spent invitation; recovery is the existing MFA reset by root. The key is pre-checked against root keys only.
- Revoking an accepted invitation does not revoke its attestation (separate route, by design).
- The status summary does not apply the AML guard for the invitation source.
