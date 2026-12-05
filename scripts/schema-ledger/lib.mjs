// Shipped-schema ledger: mirrors SurrealForge's `schema_migration` checksums so an in-place edit fails in CI,
// not in the production schema job. Rule and rationale: Persistence/SurrealDb/AGENTS.md §shipped-files.
import { createHash } from "node:crypto";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";

export const LEDGER_PATH = "Persistence/SurrealDb/shipped-schema-ledger.json";

const sha256 = (path) => createHash("sha256").update(readFileSync(path)).digest("hex");

const surqlFiles = (directory) =>
  existsSync(directory) ? readdirSync(directory).filter((name) => name.endsWith(".surql")).sort() : [];

/** The bytes the schema job applies: Generated/Schemas overlaid by CompatibilityBaselines, then Migrations. */
export function deployedChecksums(root) {
  const surreal = join(root, "Persistence", "SurrealDb");
  const schemas = {};
  for (const name of surqlFiles(join(surreal, "Generated", "Schemas"))) schemas[name] = sha256(join(surreal, "Generated", "Schemas", name));
  for (const name of surqlFiles(join(surreal, "CompatibilityBaselines"))) schemas[name] = sha256(join(surreal, "CompatibilityBaselines", name));
  const migrations = {};
  for (const name of surqlFiles(join(surreal, "Migrations"))) migrations[name] = sha256(join(surreal, "Migrations", name));
  return { schemas, migrations };
}

/** Problems that would make `surrealforge up` abort (changed/removed shipped file) or leave a file unguarded. */
export function checkLedger(ledger, deployed) {
  const problems = [];
  for (const kind of ["schemas", "migrations"]) {
    for (const [name, expected] of Object.entries(ledger[kind] ?? {})) {
      const actual = deployed[kind][name];
      if (actual === undefined) problems.push(`${kind}/${name}: shipped file was removed`);
      else if (actual !== expected) {
        problems.push(kind === "schemas"
          ? `schemas/${name}: shipped bytes changed in place. Copy the shipped file into CompatibilityBaselines/ and add the change as a Migrations/ file (DEFINE ... OVERWRITE).`
          : `migrations/${name}: an applied migration was edited. Add a new migration instead.`);
      }
    }
    for (const name of Object.keys(deployed[kind])) {
      if (!(name in (ledger[kind] ?? {}))) problems.push(`${kind}/${name}: not in the ledger. Run: node scripts/check-schema-ledger.mjs --record`);
    }
  }
  return problems;
}

/** Adds files the ledger has not seen; never rewrites a recorded checksum. */
export function recordNew(ledger, deployed) {
  const next = { schemas: { ...(ledger.schemas ?? {}) }, migrations: { ...(ledger.migrations ?? {}) } };
  for (const kind of ["schemas", "migrations"]) {
    for (const [name, checksum] of Object.entries(deployed[kind])) if (!(name in next[kind])) next[kind][name] = checksum;
  }
  for (const kind of ["schemas", "migrations"]) next[kind] = Object.fromEntries(Object.entries(next[kind]).sort(([a], [b]) => a.localeCompare(b)));
  return next;
}
