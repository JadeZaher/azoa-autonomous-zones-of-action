#!/usr/bin/env node
// Fails when a shipped schema or migration file changed in place (would abort the production schema job).
// Run: node scripts/check-schema-ledger.mjs [--record]   (see Persistence/SurrealDb/AGENTS.md §shipped-files)
import { readFileSync, writeFileSync, existsSync } from "node:fs";
import { LEDGER_PATH, checkLedger, deployedChecksums, recordNew } from "./schema-ledger/lib.mjs";

const ledger = existsSync(LEDGER_PATH) ? JSON.parse(readFileSync(LEDGER_PATH, "utf8")) : { schemas: {}, migrations: {} };
const deployed = deployedChecksums(".");

if (process.argv.includes("--record")) {
  writeFileSync(LEDGER_PATH, `${JSON.stringify(recordNew(ledger, deployed), null, 2)}\n`);
}

const current = JSON.parse(readFileSync(LEDGER_PATH, "utf8"));
const problems = checkLedger(current, deployed);
if (problems.length > 0) {
  console.error(`Shipped-schema ledger check failed (${problems.length}):\n  ${problems.join("\n  ")}`);
  process.exit(1);
}
console.log(`Shipped-schema ledger OK: ${Object.keys(current.schemas).length} schema files, ${Object.keys(current.migrations).length} migrations.`);
