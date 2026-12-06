#!/usr/bin/env node
// Deterministic sharding of the integration suite by test class; see scripts/ci/AGENTS.md.
//   classes <list-tests.txt>                       -> sorted unique class names on stdout
//   filter  <classes.txt> <shards> <index> <base>  -> vstest filter for shard <index> on stdout
//   verify  <classes.txt> <shards> <trx-root>      -> exits 1 unless every class ran in exactly its one shard
import { readFileSync, readdirSync, existsSync, statSync, writeFileSync } from "node:fs";
import { createHash } from "node:crypto";
import { join } from "node:path";

const weightsPath = new URL("./integration-class-weights.json", import.meta.url);

// "Ns.Class.Method(args)" -> "Ns.Class" (xunit and TRX both use this display-name shape).
export const classOf = (testName) => {
  const bare = testName.split("(")[0].trim();
  const cut = bare.lastIndexOf(".");
  return cut < 0 ? null : bare.slice(0, cut);
};

export const parseListTests = (text) => {
  const classes = new Set();
  let listing = false;
  for (const line of text.split(/\r?\n/)) {
    if (/^The following Tests are available:/.test(line)) { listing = true; continue; }
    if (!listing || !/^\s{2,}\S/.test(line)) continue;
    const name = classOf(line.trim());
    if (name) classes.add(name);
  }
  return [...classes].sort();
};

const stableHash = (value) => createHash("sha256").update(value).digest().readUInt32BE(0);

// Known classes: longest-processing-time-first bins from recorded seconds. Unknown (new) classes: stable hash mod N.
export const assign = (classes, shards, weights = {}) => {
  const bins = Array.from({ length: shards }, () => ({ load: 0, classes: [] }));
  const known = classes.filter((name) => weights[name] > 0).sort((a, b) => weights[b] - weights[a] || a.localeCompare(b));
  for (const name of known) {
    const target = bins.reduce((best, bin, index) => (bin.load < bins[best].load ? index : best), 0);
    bins[target].load += weights[name];
    bins[target].classes.push(name);
  }
  const averageLoad = known.length ? bins.reduce((sum, bin) => sum + bin.load, 0) / known.length : 1;
  for (const name of classes.filter((candidate) => !(weights[candidate] > 0))) {
    const bin = bins[stableHash(name) % shards];
    bin.load += averageLoad;
    bin.classes.push(name);
  }
  return bins.map((bin) => bin.classes.sort());
};

const loadWeights = () => (existsSync(weightsPath) ? JSON.parse(readFileSync(weightsPath, "utf8")) : {});
const readClasses = (path) => readFileSync(path, "utf8").split(/\r?\n/).filter(Boolean);
const escapeFilterValue = (value) => value.replace(/[\\()&|=!~]/g, (character) => `\\${character}`);

const trxResults = (path) => {
  const text = readFileSync(path, "utf8");
  const decode = (value) => value.replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&amp;/g, "&");
  const results = [];
  for (const [, attributes] of text.matchAll(/<UnitTestResult\s([^>]*?)\/?>/g)) {
    const read = (key) => (attributes.match(new RegExp(`\\b${key}="([^"]*)"`)) || [])[1];
    const [hours, minutes, seconds] = (read("duration") || "0:0:0").split(":").map(Number);
    results.push({ name: decode(read("testName") || ""), outcome: read("outcome"), seconds: hours * 3600 + minutes * 60 + seconds, start: Date.parse(read("startTime")), end: Date.parse(read("endTime")) });
  }
  return results;
};

const findTrx = (root) => {
  const found = [];
  const walk = (directory) => {
    for (const entry of readdirSync(directory)) {
      const path = join(directory, entry);
      if (statSync(path).isDirectory()) walk(path);
      else if (/^integration-shard-\d+\.trx$/.test(entry)) found.push(path);
    }
  };
  walk(root);
  return found;
};

const command = process.argv[2];
if (command === "classes") {
  process.stdout.write(`${parseListTests(readFileSync(process.argv[3], "utf8")).join("\n")}\n`);
} else if (command === "filter") {
  const [classesPath, shards, index, base] = process.argv.slice(3);
  const mine = assign(readClasses(classesPath), Number(shards), loadWeights())[Number(index)];
  if (!mine.length) throw new Error(`Shard ${index} of ${shards} has no classes.`);
  // Trailing dot keeps "Ns.Foo" from also matching "Ns.FooBar".
  const classFilter = mine.map((name) => `FullyQualifiedName~${escapeFilterValue(name)}.`).join("|");
  process.stdout.write(`(${base})&(${classFilter})`);
} else if (command === "verify") {
  const [classesPath, shardsText, trxRoot] = process.argv.slice(3);
  const shards = Number(shardsText);
  const discovered = readClasses(classesPath);
  const expected = assign(discovered, shards, loadWeights());
  const problems = [];
  const owner = new Map();
  const seconds = new Map();
  const wall = new Map();
  const files = findTrx(trxRoot);
  for (const path of files) {
    const index = Number(path.match(/integration-shard-(\d+)\.trx$/)[1]);
    if (index >= shards) problems.push(`unexpected TRX for shard ${index} (INTEGRATION_SHARDS=${shards}): ${path}`);
  }
  let total = 0;
  const outcomes = {};
  for (let shard = 0; shard < shards; shard += 1) {
    const matching = files.filter((path) => path.endsWith(`integration-shard-${shard}.trx`));
    if (matching.length !== 1) { problems.push(`shard ${shard}: expected 1 TRX, found ${matching.length}`); continue; }
    const results = trxResults(matching[0]);
    const ran = new Set();
    // Wall cost per class: time since the previous test ended, so host/namespace start-up is charged to the class that pays it.
    let previousEnd = null;
    for (const result of [...results].sort((a, b) => a.start - b.start)) {
      const cost = previousEnd === null ? result.seconds : Math.max(result.seconds, (result.end - previousEnd) / 1000);
      previousEnd = Math.max(previousEnd ?? 0, result.end);
      wall.set(classOf(result.name), (wall.get(classOf(result.name)) || 0) + cost);
    }
    for (const result of results) {
      const name = classOf(result.name);
      ran.add(name);
      seconds.set(name, (seconds.get(name) || 0) + result.seconds);
      outcomes[result.outcome] = (outcomes[result.outcome] || 0) + 1;
    }
    total += results.length;
    console.log(`shard ${shard}: ${results.length} tests, ${ran.size} classes`);
    for (const name of ran) {
      if (owner.has(name)) problems.push(`class in two shards: ${name} (${owner.get(name)} and ${shard})`);
      owner.set(name, shard);
      if (!expected[shard].includes(name)) problems.push(`class ran in shard ${shard} but is assigned elsewhere or undiscovered: ${name}`);
    }
    for (const name of expected[shard]) if (!ran.has(name)) problems.push(`assigned to shard ${shard} but produced no results: ${name}`);
  }
  for (const name of discovered) if (!owner.has(name)) problems.push(`discovered class never ran: ${name}`);
  console.log(`discovered classes: ${discovered.length}; executed classes: ${owner.size}; executed tests: ${total}; outcomes: ${JSON.stringify(outcomes)}`);
  const slowest = [...wall].sort((a, b) => b[1] - a[1]);
  console.log(`test-method seconds: ${[...seconds.values()].reduce((a, b) => a + b, 0).toFixed(0)}; wall seconds incl. start-up: ${[...wall.values()].reduce((a, b) => a + b, 0).toFixed(0)}`);
  console.log("slowest classes (wall seconds incl. start-up):");
  for (const [name, value] of slowest.slice(0, 10)) console.log(`  ${value.toFixed(1)}  ${name}`);
  if (process.env.SHARD_WEIGHTS_OUT) {
    writeFileSync(process.env.SHARD_WEIGHTS_OUT, `${JSON.stringify(Object.fromEntries(slowest.map(([n, v]) => [n, Math.max(1, Math.round(v))])), null, 1)}\n`);
  }
  if (problems.length) { console.error(problems.join("\n")); process.exit(1); }
  console.log("exactly-once check passed");
} else if (command) {
  console.error(`unknown command: ${command}`);
  process.exit(2);
}
