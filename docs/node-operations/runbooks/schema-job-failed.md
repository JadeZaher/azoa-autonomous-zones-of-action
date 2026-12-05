---
type: runbook
---

# Schema job failed

**Symptoms:** an `azoa-schema` deployment is `CRASHED`/`FAILED`; `/health` shows `schema-version` Degraded naming files
"not applied" or "differs"; new routes return 500 with `no such field exists` or `The table '…' does not exist`.

## 1. Read the job log

Railway: `railway logs --project <id> --environment production --service azoa-schema --deployment <id>`.

- `checksum mismatch detected for N file(s): <name>: prior=<sha> current=<sha>` — a shipped file was edited in place. Go to 2.
- A SurrealQL error on a migration — fix the migration (it never applied; editing it is allowed only if the ledger has no
  row for it), merge, and let the job rerun.
- `SurrealDB is not reachable` — database outage, not a schema problem.

Nothing from a failed run is applied: SurrealForge checks every checksum before it applies any file.

## 2. Checksum mismatch: restore the shipped bytes, ship the change as a migration

Do **not** pass `--force`. It accepts every mismatch in the batch (it cannot name files), and with `IF NOT EXISTS`
definitions it adds new fields but never changes an existing definition or backfills old rows.

1. Find the last commit whose schema job succeeded (`railway deployment list --service azoa-schema`). For each named file,
   confirm `git show <commit>:Persistence/SurrealDb/Generated/Schemas/<file> | sha256sum` equals the logged `prior`.
2. Write those bytes to `Persistence/SurrealDb/CompatibilityBaselines/<file>` (same name). Pin the checksum in
   `tests/AZOA.WebAPI.Tests/Core/SurrealDeploymentLeastPrivilegeContractTests.cs` and list it in that directory's README.
3. Read `git diff <commit>..HEAD -- <file>`. If anything is removed, retyped or tightened, stop: that needs an owner
   decision and a data plan. If it is additive, add `Persistence/SurrealDb/Migrations/<yyyyMMdd_HHmmss>__<what>.surql`
   with the same clauses as `DEFINE FIELD/INDEX … OVERWRITE`, plus `UPDATE … SET <field> = <default> WHERE <field> = NONE`
   for each new required field.
4. `node scripts/check-schema-ledger.mjs --record` (adds only new files), then the usual tests.
5. Take a volume backup of the SurrealDB service (Railway volume backups) before merging.
6. Merge. Watch for `Schema job completed successfully.` and `applied N`, then confirm `/health` `schema-version` Healthy.

Worked example: 2026-12-05, PR #70, `Migrations/20261205_230000__add_mcp_connector_oidc_fields.surql`.
