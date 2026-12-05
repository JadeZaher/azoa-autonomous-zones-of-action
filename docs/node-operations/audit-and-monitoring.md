---
type: doc
scope: docs/node-operations
---

# Audit and monitoring

## The audit chain

`node_admin_audit` is append-only and hash-chained. Hash = `sha256(prevHash \n seq \n at \n actor \n action \n target \n outcome \n detail)`, genesis
`prevHash` = 64 zeros (`Services/NodeAdmin/AGENTS.md` §audit). What is recorded:

| Source | Rows |
|---|---|
| Every node-admin write | `intent` before the action (audit down -> 503 `AUDIT_UNAVAILABLE`, action not run), then `ok`, `denied` or `failed` |
| Every 403 for a node admin | `authz.denied` |
| `kyc.read`, `users.read`, `money.read` reads | one `read` row after execution (query names, never values) |
| Login, lock, enrollment | `auth.session`, `auth.lock`, `enroll.*`, `admin.reenrollment_required`, `root.revision_advanced` |
| Invitations | `invite.*` ([onboarding-and-invitations.md](onboarding-and-invitations.md)) |
| System wallets | intent + outcome per action ([custody.md](custody.md)) |
| Anonymous noise | rolled up every 5 minutes as `auth.anonymous_failures {count, reasons}` |

`audit.read` reads are not themselves audited. Never logged: signatures, TOTP codes, tokens, enrollment tokens.
The legacy operator is attributed only in domain audits (`legacy-operator`) and the custody rows; it does not produce the per-route filter rows.

Domain audits also carry an `actor` (`legacy-operator`, `admin:<id>`, `root:<fp>`): KYC control, governance, fee, treasury, action recovery.

## Verify the chain

`azoa-node audit verify` recomputes the chain locally, pins the last verified `(seq, hash)` in `~/.azoa/audit-pins/<profile>.json`, cross-checks the server's
own `GET /api/node-admin/audit/verify`, and exits `6` on a tampered row, a regressed head, a changed hash at a pinned sequence, or a local/server
disagreement (`tools/azoa-node-cli/README.md` Key handling, Exit codes). `--full` rescans from genesis (server throttles to once a minute per
principal). The server keeps no schedule: **run it on a cadence you set** (the governance doc requires one at the start and end of every AI session and at least daily
when active). The chain makes silent edits detectable, not impossible: a database root can rewrite it; signed external checkpoints are deferred.

Read recent rows: `azoa-node audit tail --limit 50` (`--follow` is not implemented).

## Health

| Probe | Meaning |
|---|---|
| `GET https://api.azoa.ardanova.com/health` | JSON, checks `storage-db`, `kyc-schema`, `provider-monitor`, `real-value-configuration` (`Observability/HealthCheckExtensions.cs:21-36`) |
| `GET https://azoa.ardanova.com/api/health` | `{"status":"ready"}` only if the API's `/health` answered within 3 s (`frontend/src/app/api/health/route.ts`) |
| `azoa-node whoami` | login works, principal and permissions as expected |
| Railway deployment status | `SUCCESS` for `azoa-schema`, `azoa-api`, `azoa-frontend` |

The `real-value-configuration` check reports on the posture; an unhealthy result after a variable change is a stop condition
([ai-operator-governance.md](ai-operator-governance.md)).

## Logs

Console logs on Railway (`Logging__LogLevel__Default`; `appsettings.Production.json` sets Critical; the live node overrides it to `Information` so application logs stay visible).
Optional JSONL exception log (`Diagnostics__JsonlExceptionLogger__*`) and OTLP export (`OpenTelemetry__Otlp__Endpoint`)
(`RUNBOOK.md:201-215`). Critical lines worth alerting on: `NodeAdminRepeatedLock`, `NodeAdminRootCreatedOwner`,
`NodeAdminReadAuditUnavailable`, `PlatformInvitationAuditUnavailable`, `NodeAdminAnonymousFailure` (`Services/NodeAdmin/AGENTS.md`,
`Services/PlatformInvitations/AGENTS.md` §audit). Bridge-specific monitoring: `docs/RESIDUAL-RISK-RUNBOOK.md` section 3.

## Local activity log (AI operators)

An AI operator keeps its own record of every call it makes, kept outside the repo, in addition to the server audit. See
[ai-operator-governance.md](ai-operator-governance.md#4-required-audit-trail).

**Verify:** `azoa-node audit verify` exits `0`; `azoa-node audit tail --limit 5` shows your own latest write with the expected actor.
