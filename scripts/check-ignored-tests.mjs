#!/usr/bin/env node
// Fails when a test source under tools/ frontend/ sdk/ devkit/ tests/ is git-ignored (silently uncommittable).
// Run: node scripts/check-ignored-tests.mjs   (see AGENTS.md "Test")
import { existsSync, readdirSync } from "node:fs";
import { execFileSync } from "node:child_process";

const roots = ["tools", "frontend", "sdk", "devkit", "tests"];
const testPattern = /\.(test|spec)\.(ts|tsx|js|jsx|mjs|cjs)$/;
const generatedDirectory = /(^|\/)(node_modules|dist|build|out|\.next|bin|obj|coverage)\//;

const git = (args, input) => execFileSync("git", args, { encoding: "utf8", input, maxBuffer: 256 * 1024 * 1024 });

// Walk the working tree (skipping generated dirs) so ignored files are seen too.
const candidates = new Set();
const walk = (directory) => {
  for (const entry of readdirSync(directory, { withFileTypes: true })) {
    const path = `${directory}/${entry.name}`;
    if (entry.isDirectory()) { if (!generatedDirectory.test(`${path}/`)) walk(path); }
    else if (testPattern.test(path)) candidates.add(path);
  }
};
for (const root of roots) if (existsSync(root)) walk(root);

const ignored = [];
const paths = [...candidates];
if (paths.length > 0) {
  // check-ignore exits 1 when nothing is ignored; --no-index so tracked-but-matching rules are caught too.
  try {
    ignored.push(...git(["check-ignore", "--no-index", "-z", "--stdin"], paths.join("\0")).split("\0").filter(Boolean));
  } catch (error) {
    if (error.status !== 1) throw error;
  }
}

if (ignored.length > 0) {
  console.error("Test files matched by .gitignore (they would never be committed):");
  for (const path of ignored) console.error(`  ${path}`);
  console.error("Fix the .gitignore rule; do not ignore test sources.");
  process.exit(1);
}
console.log(`check-ignored-tests: ${candidates.size} test files, none git-ignored.`);
