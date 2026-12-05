---
type: runbook
scope: docs/node-operations
---

# Rotate the legacy operator password

Who: the owner (Railway variables). Source: `RUNBOOK.md:117-150`, `docs/NODE-HOST.md` section 3.

1. Generate a new password (24-72 bytes, from a password manager). Save it in the owner's vault first.
2. On `azoa-api`: set `NodeOperator__Password` to the new value and **increase** `NodeOperator__CredentialRevision` by 1 (username may also change, 3-64 canonical lowercase characters). Never decrement or reuse a revision for different credentials; a rollback is refused.
3. The change redeploys the API. Wait for `SUCCESS`.
4. Optional, for an incident: use the console's "Revoke all operator sessions" action (`frontend/src/app/operator/AGENTS.md` §Trust boundary).
5. Update the backup entry named in `SECRETS-INDEX.md` (rotation date only; no value in the index).

**Verify:** `/operator/login` with the new password succeeds and the old one fails; `GET /health` is `200`; named-admin logins are unaffected (`azoa-node whoami`).
