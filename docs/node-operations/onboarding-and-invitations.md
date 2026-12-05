---
type: doc
scope: docs/node-operations
---

# Onboarding and invitations

## Registration modes

`Registration__Mode` = `Open` | `InviteOnly` | `Closed` (`Managers/UserManager.cs:488`). Rules, all from `ModeOf`:

- Mode unset: the legacy switches decide (allowed -> Open, else Closed).
- `Registration__Enabled=false`, or an unparseable value, is a kill switch: Closed whatever Mode says. A typo in Mode reads as Closed.
- `Open` in Production without `AllowPublicSelfServiceInProduction` reads as `InviteOnly` (`UserManager.cs:500`).
- Applies to password registration, first wallet sign-in and first OAuth sign-in. Already-bound wallets and providers always sign in.

As observed on 2026-12-05: `Registration__Mode=InviteOnly`, `Registration__Invitations__BaseUrl=https://azoa.ardanova.com` on `azoa-api`.
A request without an invitation returns **403 `INVITATION_REQUIRED`**; an unknown, expired, used, revoked, wrong-kind or wrong-email
token returns 403 `INVITATION_INVALID` (`Services/PlatformInvitations/AGENTS.md` §mode).

## Invitation kinds

| Kind | Result for the invitee | Needs (named admin) | Console / CLI |
|---|---|---|---|
| `dapp-builder` | account with `dapp:developer` | `invites.manage` | `/operator/invitations`; `azoa-node invite create --kind dapp-builder` |
| `dapp-builder`, **verified** | the above plus a platform invite attestation honoured by the KYC gate | `invites.manage` **and** `kyc.decide` | the CLI sends `verified: true` unless `--unverified` is passed (`tools/azoa-node-cli/src/cli.ts:269`, `:275`) |
| `node-admin` | a pending admin who still enrolls TOTP and needs activation | `invites.manage` **and** `admins.manage`, and the role must not exceed the inviter's permissions; role is any built-in except `node-owner` | `azoa-node invite create --kind node-admin --role <id>` |

Refusals are 403 `ESCALATION_REFUSED` (`Services/PlatformInvitations/AGENTS.md` §permissions). The legacy operator is unrestricted but
must state `verified` explicitly. **Default to `--unverified` unless the owner has said the person is trusted.**

Lifetime default 168 h, max 720 h. Token is 32 random bytes, stored only as a hash (`§tokens`).

## Links and tokens

The link is `https://azoa.ardanova.com/invite#<token>` (`{base}/invite#{token}`). The fragment is never sent to a server; the SPA
POSTs the token to `POST /api/invitations/preview` (JSON `{token}`, never a query string). The link is shown **once** at creation.
Deliver it out of band; never paste it into a ticket or log. Nothing server-side logs the raw token (`§token-logging`).

## Email

An email-bound invite withholds the role and verification until the mailbox is proven (`§email-binding`). With
`Email__Provider=resend` the node mails real messages through Resend (`Services/Auth/IOutboundEmailSender.cs`, `ResendEmailSender`):

- **Invite email.** Creating an email-bound invite mails `{base}/invite#{token}` to that address, stating that the link works once and
  when it expires. `POST /api/operator/invitations` takes `sendEmail` (default true when an address is bound and a real provider is
  configured; `false` to hand the link over yourself) and answers `emailSent` and `emailStatus` (`sent` | `failed`). A failed send never
  loses the invite: copy the link from the response and deliver it yourself. The console shows an "Email this invite" checkbox once an
  address is typed, and "Sent to a***@..." after creation.
- **Email proof.** `POST connect/account/email-proof` mails the 8-digit code (15 minutes). A failed send answers 400, so retry.
- **Audit copy.** Every provider-bound message leaves an `email_outbox` row: masked recipient, protected and REDACTED body (no invite
  token, no code), provider message id, status, attempts. The chained node-admin audit gets `invite.emailed` (masked address, provider id).
- **Retries.** Up to three attempts on 429/5xx/timeouts with backoff; the `Idempotency-Key` is derived from the message id
  (`azoa-<kind>-<id>`), so a retry never double-sends.

With `Email__Provider=stub` (the default) nothing is sent and email-bound invitations can only be proven where codes are readable
(Development logs). Keys: [configuration.md](configuration.md#email), [secrets.md](secrets.md).

## Verified invitation and the KYC gate

The attestation is honoured by the gate in every posture, except under an AML hold or when the latest decisive vendor verdict
(APPROVED or REJECTED) is REJECTED. Revoke with `POST /api/operator/users/{userId}/invite-attestation/revoke`; the gate then falls back
to vendor KYC. Revoking an invitation never deletes the account or its attestation. See [verification-and-kyc.md](verification-and-kyc.md).

What it covers: every KYC-gated route (wallet generate, fungible and NFT creation, allocation, holds, swaps, fiat), whether the member
signs in or uses a self-issued API key, in every tenant lineage. What it does not cover: tenant KYB, developer access (needed for
`token:create:sign` keys), node governance policy, custody being enabled, and an AML hold. To see why a member is refused, read
`GET /api/operator/users/{userId}/verification-diagnosis` (`kyc.read`; returns `allowed`, `factor`, `holdCause`). The member only
sees a neutral `IN_REVIEW`. An AML hold is decided with
(`POST api/operator/kyc/aml-reviews/{userId}/decision`, `kyc.decide`).

## Audit

`invite.created`, `invite.revoked`, `invite.accepted`, `invite.attestation_granted`, `invite.attestation_revoked` chain into
`node_admin_audit` (`§audit`). Create-and-revoke procedure: [runbooks/create-invite.md](runbooks/create-invite.md); admin
onboarding: [runbooks/onboard-platform-admin.md](runbooks/onboard-platform-admin.md).

**Verify:** (1) `POST /api/user/register` without a token returns 403 `INVITATION_REQUIRED`. (2) `azoa-node invite list --status pending`
shows the new invitation. (3) Open the link in a browser: the `/invite` page renders with the site's runtime configuration (the page
once shipped without it; only a live run catches that).
