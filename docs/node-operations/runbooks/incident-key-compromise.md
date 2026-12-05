---
type: runbook
scope: docs/node-operations
---

# Incident: suspected key compromise

First: **stop** AI writes ([ai-operator-governance.md](../ai-operator-governance.md) section 8), tell the owner, keep the local log. Do not "clean up" before evidence is saved.

1. **Scope it.** `azoa-node audit tail --limit 200` and `azoa-node audit verify --full`. Look for logins you do not recognise (`auth.session`), `auth.lock`, `authz.denied`, writes you did not make. A failed verify means the chain itself may be altered: treat the database as suspect.
2. **Contain** (owner; most need `admins.manage` or Railway access):
   | What leaked | Action |
   |---|---|
   | A named admin's key or TOTP | `azoa-node admins revoke-sessions <id>`, then `admins suspend <id>`, or `mfa reset <id>` (root issues the new token). A role/status change ends that admin's sessions (`Services/NodeAdmin/AGENTS.md` §invariants) |
   | The AI account's seed/key | as above for `ai-operator`; re-enroll from a clean machine; review every write since the last good verify |
   | Root key | remove it from `NodeAdmin__RootPublicKeys`, raise `NodeAdmin__RootKeyRevision`, redeploy (ends all root sessions); `azoa-node root env --railway ... --yes` renders this |
   | Legacy operator password | [rotate-operator-password.md](rotate-operator-password.md) and "Revoke all operator sessions" |
   | `Jwt__Key` | rotate (every login token dies; node-admin challenges change), redeploy |
   | Railway or GitHub token | revoke at the provider first, then review deployments and variable history |
   | Vendor / Stripe key | rotate at the vendor, update the variable |
   | Wallet encryption key | do not change in place; escalate to the owner (key rotation is `POST /api/admin/key-rotation/rotate`, `keys.rotate`) |
3. **Check money and wallets.** `azoa-node api GET /api/operator/custody/wallets`; money reads (`money.read`). Posture is testnet, so the loss is bounded; still record it.
4. **Rebuild trust.** New keys, new TOTP, fresh `azoa-node audit verify --full` (a new pin), record in `SECRETS-INDEX.md` (dates only).
5. **Write down** what happened, the audit seq range, and what changed in this policy.

**Verify:** the compromised credential no longer logs in (`AUTH_FAILED`), no sessions remain (`azoa-node sessions list`), `audit verify` exits `0` from a fresh pin, and `GET /health` is `200`.
