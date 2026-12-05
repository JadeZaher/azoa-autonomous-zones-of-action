---
type: runbook
scope: docs/node-operations
---

# Create an invitation

Who: `invites.manage` (unverified dapp-builder). Verified or node-admin invitations need more ([onboarding-and-invitations.md](../onboarding-and-invitations.md)).
AI operators: unverified, not email-bound, `zz-` display name ([ai-operator-governance.md](../ai-operator-governance.md)).

1. Log in (key + TOTP; writes need a login within 10 minutes): `azoa-node login --profile <profile>`.
2. Create:
   `azoa-node invite create --kind dapp-builder --unverified --display-name "zz-<purpose>" --expires-in-hours 24 --note "<reason>" --profile <profile>`
   Omitting `--unverified` sends `verified: true` (`tools/azoa-node-cli/src/cli.ts:275`) and fails with `ESCALATION_REFUSED` for an admin without `kyc.decide`.
   `--email` binds the invite to an address and, because the node mails through Resend, emails the link to it (once, expiring). AI operators still never bind an email. Test mail with `delivered@resend.dev`, never a real mailbox.
3. The CLI prints the link once: `https://azoa.ardanova.com/invite#<token>`. Hand it to the invitee over a private channel. Do not paste it into a ticket, PR or log.
4. Track: `azoa-node invite list --status pending --profile <profile>`.
5. Withdraw if unused or after a test: `azoa-node invite revoke <id> --profile <profile>`.
   Revoking an accepted invitation does not delete the account or its attestation; use `POST /api/operator/users/{userId}/invite-attestation/revoke` (needs `kyc.decide`: owner).

Console alternative: `/operator/invitations` (legacy operator session).

**Verify:** the id is in `invite list`; `POST https://api.azoa.ardanova.com/api/invitations/preview` with `{"token":"<token>"}` returns the invitation kind (anonymous; never put the token in a query string);
the audit tail shows `invite.created`. After acceptance, `invite list --status accepted` shows it and the audit shows `invite.accepted`.
