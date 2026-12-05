---
type: doc
scope: docs/node-operations
---

# AZOA node operations handbook

For people and AI agents who run an AZOA node. It describes what the code does and, where marked
**as observed on 2026-12-05**, what the live node was doing that day. Code facts carry `path:line`
citations; anything not verified is written "unverified" and collected in [known-gaps.md](known-gaps.md).
No secret values appear anywhere in this handbook.

Existing documents stay authoritative for their own topics and are linked, not copied:
[docs/NODE-HOST.md](../NODE-HOST.md) (self-hosting reference), [deploy/railway/DEPLOY.md](../../deploy/railway/DEPLOY.md)
(attested-promotion design), [docs/RESIDUAL-RISK-RUNBOOK.md](../RESIDUAL-RISK-RUNBOOK.md) (stuck bridge operations),
[docs/GO-TO-PROD.md](../GO-TO-PROD.md) (deprecated; historical gates only).

## 10-minute orientation

1. **What runs.** Three AZOA services plus SurrealDB on one Railway project ([architecture.md](architecture.md)).
   Merging to `main` redeploys all three ([deploy-and-rollback.md](deploy-and-rollback.md)).
2. **Who can do what.** Two operator identities exist: the *legacy operator* (one password, drives the web console)
   and *named node admins* (Ed25519 key + TOTP, CLI, role-based, hash-chained audit)
   ([identities-and-roles.md](identities-and-roles.md)).
3. **Posture.** Live mode on Algorand testnet, fiat in Stripe test mode, real-value bridging off. Nothing here moves
   real money ([simulation-and-test-postures.md](simulation-and-test-postures.md)).
4. **Who gets in.** Registration is invite-only; operators issue invitations ([onboarding-and-invitations.md](onboarding-and-invitations.md)).
5. **Who may spend.** Gates are KYC (vendor, operator attestation, or invite attestation) ([verification-and-kyc.md](verification-and-kyc.md)).
6. **After any deploy**, run [runbooks/post-deploy-validation.md](runbooks/post-deploy-validation.md).
7. **If an AI is operating**, read [ai-operator-governance.md](ai-operator-governance.md) first; it is the policy.

## Map

| Topic | Page |
|---|---|
| Services, data store, trust boundaries, identities | [architecture.md](architecture.md) |
| How production deploys, health, rollback, the DEPLOY.md mismatch | [deploy-and-rollback.md](deploy-and-rollback.md) |
| Every operationally relevant setting | [configuration.md](configuration.md) |
| Operator, root, admins, role permission sets, dapp and tenant roles | [identities-and-roles.md](identities-and-roles.md) |
| Invitations and registration modes | [onboarding-and-invitations.md](onboarding-and-invitations.md) |
| KYC vendor, attestations, AML hold | [verification-and-kyc.md](verification-and-kyc.md) |
| System custodial wallets and member wallets | [custody.md](custody.md) |
| OIDC clients and the mobile app link | [oidc-and-app-links.md](oidc-and-app-links.md) |
| Custom domains, DNS, certificates | [domains-and-certificates.md](domains-and-certificates.md) |
| Audit chain, health, logs | [audit-and-monitoring.md](audit-and-monitoring.md) |
| Where secrets live, rotation | [secrets.md](secrets.md) |
| What "Simulated" is, what can be driven on testnet | [simulation-and-test-postures.md](simulation-and-test-postures.md) |
| Mobile authenticator | [mobile-authenticator.md](mobile-authenticator.md) |
| Rules for AI operators | [ai-operator-governance.md](ai-operator-governance.md) |
| Open risks and unverified facts | [known-gaps.md](known-gaps.md) |

## Runbooks

[create-invite](runbooks/create-invite.md) ·
[onboard-platform-admin](runbooks/onboard-platform-admin.md) ·
[create-custody-operator](runbooks/create-custody-operator.md) ·
[create-system-wallet](runbooks/create-system-wallet.md) ·
[register-oidc-client](runbooks/register-oidc-client.md) ·
[rotate-operator-password](runbooks/rotate-operator-password.md) ·
[fix-stuck-certificate](runbooks/fix-stuck-certificate.md) ·
[post-deploy-validation](runbooks/post-deploy-validation.md) ·
[test-fiat-onramp](runbooks/test-fiat-onramp.md) ·
[incident-key-compromise](runbooks/incident-key-compromise.md)

## Operating rules learned in the rollout

1. **Validate in the real environment after every deploy.** Each lane passed its own stand-in tests, and the public
   `/invite` page still shipped without the site's runtime configuration; only a live browser run caught it.
2. **A permission ending in `.read` is auto-granted to read-only roles.** A new sensitive read permission must be excluded
   explicitly, as `custody.wallets.read` is (`Core/NodeAdminPermissions.cs:41-43`).
3. **A verification grant must consult the latest decisive verdict, not the latest row** (`Services/PlatformInvitations/AGENTS.md` §token-logging).
4. **Invite tokens live in URL fragments and POST bodies, never in paths or query strings** (same file, §token-logging).
5. **Custom-domain certificates can wedge. Delete and re-add the domain rather than waiting** ([runbooks/fix-stuck-certificate.md](runbooks/fix-stuck-certificate.md)).
6. **Update this handbook in the same change whenever an operating fact changes.**
