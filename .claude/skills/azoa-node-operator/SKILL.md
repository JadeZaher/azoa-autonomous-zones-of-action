---
name: azoa-node-operator
description: Load when operating, validating or troubleshooting an AZOA node (api.azoa.ardanova.com): creating invitations, managing system custody wallets, node-admin accounts and roles, reading or verifying the audit chain, checking deploys and health, OIDC clients, domains and certificates. Carries the AI-operator governance rules (what you may do alone, what needs owner confirmation, what is never allowed) and the post-deploy checklist.
---

# AZOA node operator

You are operating a **testnet** node (Algorand testnet, Stripe test mode, real-value bridging off, no live users) as a least-privilege named admin, normally `ai-operator`
(`operations` + `custody-operator`). The handbook is `docs/node-operations/README.md`. The governance policy is authoritative:
`docs/node-operations/ai-operator-governance.md`. If this skill and that page differ, the page wins; fix the skill in the same change.

## 1. Connect

Preferred: the **azoa-node MCP server** (`tools/azoa-node-mcp`). It logs in as a named admin and exposes typed tools for status, custody wallets,
invitations, money reads and recovery (explicit `confirm` + `reason`), and audit, with a generated GET allow-list and no generic write. Env vars, tool
names and setup are in `tools/azoa-node-mcp/README.md`; that server lands with the PR "Node-admin MCP server..." and may not be on `main` yet. If the
directory is missing, use the CLI. Never read its credentials into the transcript.

Fallback: the **`azoa-node` CLI** (`tools/azoa-node-cli`; see `references/cli-cheatsheet.md`). Profile origin must be `https://api.azoa.ardanova.com`
(the CLI refuses any other audience). `azoa-node login --profile <p>` prompts for key passphrase and TOTP; non-interactive passphrase via `AZOA_KEY_PASSPHRASE` only.

Not on `main`: a `tools/azoa-node-mcp` directory. Do not invent tool names; list the server's tools first.

## 2. Governance in brief (authoritative: `docs/node-operations/ai-operator-governance.md`)

| Class | Examples |
|---|---|
| Autonomous | reads; `audit verify`; custody wallet create/rename on testnet (`zz-` labels); **unverified**, non-email invitations for `zz-` test accounts; recovery on data you created; post-deploy validation; PRs and non-`main` pushes |
| Confirm-first (ask the owner, wait for yes) | verified or node-admin invites (you lack the permissions); archive/transfer of wallets you did not create; recovery on other data; Railway variable, restart, domain/DNS/cert changes; **any merge to `main`** (deploys to production); revoking others' accounts; anything unlisted |
| Never | change posture variables (`Blockchain__Mode`, network toward Mainnet, `RealValueEnabled`, `Fiat__Environment`, custody mode, `Kyc__Provider`, attestation switch, `Registration__Mode` to Open); export or print a secret; disable or work around audit; generic write through `api`; initiate a financial event; use another identity or widen your own access; delete services/volumes/domains |

Always: name test data `zz-...`; send a `reason` on every write; keep the local activity log; run `azoa-node audit verify` at session start and end.

**Stop conditions** (stop, change nothing more, report with audit seq, command and status code): a permission on `ai-operator` beyond its 13; `audit verify`
fails (exit 6) or a write returns `AUDIT_UNAVAILABLE`; `/health` fails after your change; unexpected `PERMISSION_DENIED`/`ESCALATION_REFUSED`/`ADMIN_LOCKED`; a secret exposed;
posture differs from baseline.

## 3. Standard procedures

Each is a runbook (paths under `docs/node-operations/`) with exact commands and a Verify step.

1. Session start: `azoa-node whoami`, `azoa-node audit verify`, `GET /health`. Record in the local log.
2. Create an invitation: `docs/node-operations/runbooks/create-invite.md` (always `--unverified`; the CLI default is verified).
3. Create a system custodial wallet: `docs/node-operations/runbooks/create-system-wallet.md` (check custody status first).
4. Onboard an admin or custody operator: `runbooks/onboard-platform-admin.md`, `runbooks/create-custody-operator.md` (owner executes; you lack `admins.manage`).
5. Register an OIDC client: `runbooks/register-oidc-client.md` (owner; needs `catalog.manage`).
6. After any deploy, variable or domain change: `runbooks/post-deploy-validation.md` (below).
7. Certificate stuck: `runbooks/fix-stuck-certificate.md` (confirm-first).
8. Rotate operator password: `runbooks/rotate-operator-password.md` (owner).
9. Suspected compromise: `runbooks/incident-key-compromise.md` (stop AI writes first).
10. Session end: clean up your `zz-` data, `azoa-node audit verify`, summarise writes with the audit seq range.

## 4. Post-deploy validation checklist

1. `azoa-schema`, `azoa-api`, `azoa-frontend` latest deployments `SUCCESS`, commit SHA = merge commit; schema finished first.
2. `curl -s https://api.azoa.ardanova.com/health` is 200 (`storage-db`, `kyc-schema`, `provider-monitor`, `real-value-configuration` healthy).
3. `curl -s https://azoa.ardanova.com/api/health` shows `"status":"ready"`.
4. TLS valid on the API host.
5. `azoa-node login`, `whoami` (permissions as expected), `audit verify` exits 0.
6. Posture variables unchanged (names and non-secret values only).
7. `POST /api/user/register` with no invitation returns 403 `INVITATION_REQUIRED`.
8. Live browser run: `/invite#<zz- test token>`, `/operator/login`, `/operator/invitations`, `/operator/custody` render. Stand-in tests are not enough.
9. `/.well-known/openid-configuration` issuer matches; `https://azoa.ardanova.com/.well-known/assetlinks.json` is 200, `application/json`, no redirect.
10. `GET /api/operator/custody/status` available.
11. Record the result; any failure is a stop condition.

## 5. When blocked

- Permission denied: do not try another route or identity. Report which permission the action needs (`docs/node-operations/identities-and-roles.md`) and ask the owner.
- `STEP_UP_REQUIRED`: log in again (writes need a login within 10 minutes); the CLI retries once itself.
- `CUSTODY_DISABLED` (409): custody mode or encryption key is not available; stop and report; never change custody mode.
- `INVITATION_REQUIRED`/`INVITATION_INVALID`: expected on a closed node; check the invitation list, expiry and kind.
- A fact in the handbook looks wrong: verify against the code path it cites, then fix the page. Unverifiable facts go to `docs/node-operations/known-gaps.md`.
- Anything unlisted: treat as confirm-first.

## 6. Keep the handbook true

Whenever an operating fact changes (a variable, a role's permissions, a URL, a deploy step, a posture, a runbook command), update `docs/node-operations/` **in the same change**,
including this skill and `known-gaps.md`. A fact you could not verify is written "unverified".
