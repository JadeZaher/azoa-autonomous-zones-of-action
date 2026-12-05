#!/usr/bin/env node
import { parseArgs } from "node:util";
import { ConfigError, loadConfig } from "./config.ts";
import { runSetup } from "./setup.ts";
import { exclusive } from "./mutex.ts";
import { cleanup, formatDoctor, formatRun, listScenarios, runDoctor, runScenario, simStatus } from "./service.ts";

const USAGE = `azoa-sim <doctor|setup|list|run <scenario>|status|cleanup> [--count N] [--dry-run] [--seed S] [--run-id ID] [--confirm --reason TEXT] [--json]`;

async function main(): Promise<number> {
  const { values, positionals } = parseArgs({
    allowPositionals: true,
    options: { count: { type: "string" }, "dry-run": { type: "boolean" }, seed: { type: "string" }, "run-id": { type: "string" }, confirm: { type: "boolean" }, rotate: { type: "boolean" }, reconcile: { type: "boolean" }, chain: { type: "string" }, reason: { type: "string" }, json: { type: "boolean" } },
  });
  const [command, argument] = positionals;
  const print = (value: unknown, text: string) => console.log(values.json ? JSON.stringify(value, null, 2) : text);
  if (command === "list") {
    const rows = listScenarios();
    print(rows, rows.map((s) => `${s.name}${s.needsGenesis ? " [genesis/treasury]" : ""}\n    ${s.summary}\n    principal: ${s.principal}\n    gates: ${Object.entries(s.gates).map(([k, v]) => `${k}=${v}`).join("; ")}`).join("\n"));
    return 0;
  }
  const config = loadConfig();
  switch (command) {
    case "doctor": {
      const report = await runDoctor(config);
      print(report, formatDoctor(report));
      return report.ready ? 0 : 1;
    }
    case "setup": {
      const outcome = await exclusive(() => runSetup(config, { reason: values.reason ?? "", rotate: values.rotate === true, confirm: values.confirm === true }));
      print(outcome, [...outcome.steps, ...(outcome.operatorNeeded ? [`NEEDS OPERATOR: ${outcome.operatorNeeded}`] : [])].join("\n"));
      return outcome.ok ? 0 : 1;
    }
    case "run": {
      if (!argument) { console.error(USAGE); return 2; }
      const result = await runScenario(config, { scenario: argument, count: values.count ? Number(values.count) : undefined, dryRun: values["dry-run"], seed: values.seed, runId: values["run-id"], reason: values.reason ?? "cli", reconcile: values.reconcile === true, ...(values.chain && { chain: values.chain }) });
      print(result, formatRun(result));
      return result.status === "ok" || result.status === "dry-run" ? 0 : 1;
    }
    case "status": { const status = simStatus(config); print(status, JSON.stringify(status, null, 2)); return 0; }
    case "cleanup": { const outcome = await cleanup(config, { confirm: values.confirm === true, reason: values.reason }); print(outcome, JSON.stringify(outcome, null, 2)); return 0; }
    default: console.error(USAGE); return 2;
  }
}

main().then((code) => { process.exitCode = code; }, (error) => {
  console.error(error instanceof ConfigError ? `config error: ${error.message}` : `error: ${error instanceof Error ? error.message : String(error)}`);
  process.exitCode = 2;
});
