---
type: doc
scope: docs/node-operations
---

# Deploy and rollback

## What actually happens today (as observed on 2026-12-05)

`azoa-api`, `azoa-schema` and `azoa-frontend` are each built by Railway from the GitHub `main` branch with the repo
Dockerfile. **A merge to `main` deploys to production**, and the three services deploy **in parallel**, not serially.
There is no staging environment. The image build needs a 40-char commit SHA, which Railway supplies as
`RAILWAY_GIT_COMMIT_SHA` (`Dockerfile:15-22`).

## What `deploy/railway/DEPLOY.md` describes instead

An attested promotion pipeline: images built and attested in GitHub Actions, then `deploy/railway/serial-rollout.py`
promotes digests in order SurrealDB (preserved) -> `azoa-schema` (must reach `SUCCESS`) -> `azoa-api` (`/health`) ->
`azoa-frontend` (`/api/health`) (`deploy/railway/DEPLOY.md:25-39`, `:54-101`). It states "There are no branch-connected
production services" (`deploy/railway/DEPLOY.md:175`) and that a floating `v3` SurrealDB source "is deliberately
blocked" from that pipeline (`:62`). Both statements are false for the live node. The pipeline is a design the node is not
using. **Open risk, recorded in [known-gaps.md](known-gaps.md):** schema, API and frontend can be live at different
revisions for a window after a merge, and no attestation or serial gate stands between a merge and production.

What partly protects the window: `/health` includes `kyc-schema`, which stays Unhealthy until the KYC schema the build
writes exists, so an API built ahead of its schema should not take traffic if Railway's healthcheck path is `/health`
(`Services/Kyc/AGENTS.md` §deploy-order). The healthcheck path configured on the live service is **unverified**; the
committed template sets it (`deploy/railway/template.json`, `azoa-api` `healthcheckPath` `/health`, timeout 300 s).
That guard covers one migration. Since 2026-12-05 the general `schema-version` check covers the rest: it compares every
schema and migration file packaged in the API image with the `schema_migration` ledger and reports **Degraded** (200,
does not block a rollout), naming each file "not applied" or "differs" (`Observability/SchemaLedgerHealthCheck.cs`).

## How the schema job works

`azoa-schema` runs `docker-entrypoint.sh schema` once per deploy: it copies `Generated/Schemas/*.surql`, overlays
`CompatibilityBaselines/*.surql` (same file names, the bytes that shipped), and runs `surrealforge up --no-reconcile`:
schema files, then `Migrations/` in name order. SurrealForge records each file's name and SHA-256 in the
`schema_migration` table and skips files it has already applied. Success ends with `Schema job completed successfully.`

**A checksum mismatch** means a file that already shipped now has different bytes. The job stops before applying
anything, so every table and field in that release is missing while the API (deployed in parallel) already expects it.
Do not add `--force`: it re-runs the whole batch accepting every mismatch (it cannot be scoped to named files), and
because the definitions use `IF NOT EXISTS` it adds brand-new fields but silently leaves any changed definition and any
old row unbackfilled.
The sanctioned recovery is [runbooks/schema-job-failed.md](runbooks/schema-job-failed.md).

**Rule for changing an existing table:** never edit a shipped file. Copy the shipped bytes into
`Persistence/SurrealDb/CompatibilityBaselines/`, regenerate the golden, and add a `Migrations/<yyyyMMdd_HHmmss>__*.surql`
with `DEFINE FIELD/INDEX ... OVERWRITE` plus a backfill for any new required field. CI enforces this with
`node scripts/check-schema-ledger.mjs` (`Persistence/SurrealDb/AGENTS.md` §shipped-files).

## Ordering rule to follow regardless

Schema first, then API, then frontend. With parallel deploys you cannot enforce this, so for any change that touches
`Persistence/SurrealDb/Migrations/` or `Generated/Schemas/`:

1. Merge, then watch `azoa-schema` reach `SUCCESS` before treating the release as live.
2. Confirm `/health` is `Healthy` on the new API revision (see Verify).
3. Never edit a migration that has shipped; add a forward migration. Schema changes are forward-only
   (`deploy/railway/DEPLOY.md:39-40`; `RUNBOOK.md` diagnostics "checksum mismatch").

## Deploy a change

1. Merge the PR to `main` (confirm-first for AI operators: [ai-operator-governance.md](ai-operator-governance.md)).
2. Watch deployments: Railway dashboard, or MCP `list-deployments` / `get-deployment-diagnosis`, for `azoa-schema`, `azoa-api`, `azoa-frontend`.
3. Run [runbooks/post-deploy-validation.md](runbooks/post-deploy-validation.md).

**Verify:** all three latest deployments are `SUCCESS` and their commit SHA equals the merge commit.

## Roll back

Application rollback = redeploy the previous good deployment of `azoa-api` and `azoa-frontend` from the Railway dashboard
(deployment menu, redeploy; works for a Dockerfile-built service as a standard Railway feature, **unverified for this
project**), or revert the commit on `main` and let it redeploy. Rules:

- **Schema does not roll back.** If the bad release shipped a migration, fix forward; the previous API must tolerate the
  newer schema (the KYC migration was written that way, `Services/Kyc/AGENTS.md` §deploy-order).
- **Do not decrement `NodeOperator__CredentialRevision` or `NodeAdmin__RootKeyRevision`.** Rolling them back is refused or
  disables logins (`RUNBOOK.md:117-150`, `Services/NodeAdmin/AGENTS.md` §configuration).
- **Do not "fix" a failed deploy by flipping posture variables** (`Blockchain__Bridge__RealValueEnabled`, `Fiat__Environment`,
  `Kyc__Provider`). See the never-list in [ai-operator-governance.md](ai-operator-governance.md).
- A variable change on Railway redeploys the service; treat it as a deploy and validate it.

**Verify:** after rollback `GET /health` is `200`; `azoa-node whoami` works; `azoa-node audit verify` exits 0.

## Environment name

The live API is `Production` since 2026-12-05, matching the committed template (`deploy/railway/template.json`). The
entrypoint now refuses API-boot migrations unless `AZOA_SKIP_MIGRATIONS=1` (`docker-entrypoint.sh:158-162`); it is set.
`Logging__LogLevel__Default=Information` is set alongside so application logs survive the Production file's Critical
level. Rollback of the switch: set `ASPNETCORE_ENVIRONMENT=Staging`. See [configuration.md](configuration.md#environment-production).

## Stale text to ignore

- `docs/GO-TO-PROD.md` is marked deprecated at its own top; do not use its database sections.
- `RUNBOOK.md:75-80` says "digest-pinned API and frontend images"; the live services are branch-built.
