import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { checkLedger, deployedChecksums, recordNew } from "./lib.mjs";

const original = "DEFINE TABLE oidc_client SCHEMAFULL;\n";
const edited = `${original}DEFINE FIELD IF NOT EXISTS mcp_connector ON TABLE oidc_client TYPE bool;\n`;

function shippedTree() {
  const root = mkdtempSync(join(tmpdir(), "schema-ledger-"));
  const surreal = join(root, "Persistence", "SurrealDb");
  for (const dir of ["Generated/Schemas", "CompatibilityBaselines", "Migrations"]) mkdirSync(join(surreal, dir), { recursive: true });
  const write = (relative, text) => writeFileSync(join(surreal, relative), text);
  write("Generated/Schemas/oidc_client.surql", original);
  write("Migrations/20260101_000000__first.surql", "DEFINE FIELD OVERWRITE a ON TABLE t TYPE int;\n");
  const ledger = recordNew({}, deployedChecksums(root));
  return { root, write, ledger, cleanup: () => rmSync(root, { recursive: true, force: true }) };
}

test("the shipped tree passes", () => {
  const tree = shippedTree();
  try { assert.deepEqual(checkLedger(tree.ledger, deployedChecksums(tree.root)), []); } finally { tree.cleanup(); }
});

test("editing a shipped generated file in place fails, as the schema job would (PR #70)", () => {
  const tree = shippedTree();
  try {
    tree.write("Generated/Schemas/oidc_client.surql", edited);
    const problems = checkLedger(tree.ledger, deployedChecksums(tree.root));
    assert.equal(problems.length, 1);
    assert.match(problems[0], /schemas\/oidc_client\.surql: shipped bytes changed in place/);
  } finally { tree.cleanup(); }
});

test("the sanctioned change (baseline the shipped bytes + forward migration) passes once recorded", () => {
  const tree = shippedTree();
  try {
    tree.write("Generated/Schemas/oidc_client.surql", edited);
    tree.write("CompatibilityBaselines/oidc_client.surql", original);
    tree.write("Migrations/20260201_000000__add_mcp_connector.surql", "DEFINE FIELD OVERWRITE mcp_connector ON TABLE oidc_client TYPE bool;\n");
    const deployed = deployedChecksums(tree.root);
    assert.match(checkLedger(tree.ledger, deployed).join("\n"), /migrations\/20260201_000000__add_mcp_connector\.surql: not in the ledger/);
    assert.deepEqual(checkLedger(recordNew(tree.ledger, deployed), deployed), []);
  } finally { tree.cleanup(); }
});

test("editing an applied migration fails and --record cannot launder it", () => {
  const tree = shippedTree();
  try {
    tree.write("Migrations/20260101_000000__first.surql", "DEFINE FIELD OVERWRITE a ON TABLE t TYPE string;\n");
    const deployed = deployedChecksums(tree.root);
    const relearned = recordNew(tree.ledger, deployed);
    assert.match(checkLedger(relearned, deployed).join("\n"), /an applied migration was edited/);
  } finally { tree.cleanup(); }
});
