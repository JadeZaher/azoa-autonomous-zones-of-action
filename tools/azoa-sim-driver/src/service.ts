import { createHash } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import type { SimConfig } from "./config.ts";
import { NodeClient, type FetchLike } from "./http.ts";
import { Ledger } from "./ledger.ts";
import { EventLog } from "./log.ts";
import { doctor, inspectPosture, type Check, type DoctorReport } from "./posture.ts";
import { scrub } from "./redact.ts";
import { Run, StopRun, type StepRecord } from "./run.ts";
import { findScenario, runBody, scenarios } from "./scenarios/index.ts";

export interface RunRequest { scenario: string; count?: number; dryRun?: boolean; seed?: string; runId?: string }
export interface RunResult {
  runId: string;
  scenario: string;
  status: "ok" | "dry-run" | "stopped" | "refused" | "error";
  stop?: { kind: string; message: string };
  refusedBy?: Check[];
  writes: number;
  steps: StepRecord[];
  logPath: string;
}

interface Context { client: NodeClient; log: EventLog; ledger: Ledger }

function context(config: SimConfig, fetchImpl?: FetchLike): Context {
  const log = new EventLog(config.logPath, [config.apiKey]);
  return { log, ledger: new Ledger(config.statePath), client: new NodeClient(config, log, fetchImpl) };
}

export async function runDoctor(config: SimConfig, fetchImpl?: FetchLike): Promise<DoctorReport> {
  return doctor(config, context(config, fetchImpl).client);
}

export function listScenarios() {
  return scenarios.map((s) => ({ name: s.name, summary: s.summary, principal: s.principal, gates: s.gates, needsGenesis: s.needsGenesis, routes: s.routes }));
}

/** Run id: explicit, else derived from --seed (so a repeated seed replays), else time based. */
export function deriveRunId(request: RunRequest): string {
  if (request.runId) return request.runId.replace(/[^A-Za-z0-9]/g, "").slice(0, 16) || "run";
  if (request.seed) return "s" + createHash("sha256").update(request.seed).digest("hex").slice(0, 10);
  return Date.now().toString(36);
}

export async function runScenario(config: SimConfig, request: RunRequest, fetchImpl?: FetchLike): Promise<RunResult> {
  const scenario = findScenario(request.scenario);
  const runId = deriveRunId(request);
  const base = { runId, scenario: request.scenario, writes: 0, steps: [] as StepRecord[], logPath: config.logPath };
  if (!scenario) return { ...base, status: "error", stop: { kind: "failed", message: `Unknown scenario '${request.scenario}'. Use \`azoa-sim list\`.` } };
  const { client, log, ledger } = context(config, fetchImpl);

  // Posture gate: nothing else runs unless the node is a test-posture node.
  const posture = await inspectPosture(client, scenario.name, runId);
  if (!posture.safe) return { ...base, status: "refused", refusedBy: posture.checks.filter((c) => c.status === "fail") };

  const count = Math.max(1, Math.min(request.count ?? 1, config.maxEventsPerRun));
  const run = new Run({ config, client, ledger, log, runId, dryRun: request.dryRun === true, count, seed: request.seed ?? "" });
  try {
    const outcome = await runBody(run, scenario);
    const status = outcome.stop ? "stopped" : run.dryRun ? "dry-run" : "ok";
    return { ...base, status, ...(outcome.stop && { stop: outcome.stop }), writes: run.writesSent, steps: run.steps };
  } catch (error) {
    if (error instanceof StopRun) return { ...base, status: "stopped", stop: { kind: error.kind, message: scrub(error.message, [config.apiKey]) }, writes: run.writesSent, steps: run.steps };
    return { ...base, status: "error", stop: { kind: "failed", message: scrub(String(error), [config.apiKey]) }, writes: run.writesSent, steps: run.steps };
  }
}

export function simStatus(config: SimConfig) {
  const ledger = new Ledger(config.statePath).state;
  const writesByRun: Record<string, number> = {};
  let events = 0;
  if (existsSync(config.logPath)) {
    for (const line of readFileSync(config.logPath, "utf8").split("\n")) {
      if (!line) continue;
      events++;
      const row = JSON.parse(line);
      if (row.method !== "GET" && typeof row.status === "number" && row.status < 300) writesByRun[row.runId] = (writesByRun[row.runId] ?? 0) + 1;
    }
  }
  return {
    members: ledger.members.length, token: ledger.token?.assetId ?? null,
    invoices: ledger.invoices.length, voidedInvoices: ledger.invoices.filter((i) => i.voided).length,
    loggedEvents: events, writesByRun, logPath: config.logPath, statePath: config.statePath,
  };
}

/** Undo what the API allows (void open sim invoices); everything else is only marked archived in the local ledger. */
export async function cleanup(config: SimConfig, confirm: boolean, fetchImpl?: FetchLike) {
  const { client, ledger } = context(config, fetchImpl);
  const state = ledger.state;
  const openInvoices = state.invoices.filter((i) => !i.voided);
  const plan = {
    voidInvoices: openInvoices.map((i) => i.id),
    archiveOnly: { members: state.members.map((m) => m.subject), token: state.token?.assetId ?? null, note: "no API removes users, wallets, tokens, allocations or payment requests; they stay on the testnet node, zz-sim- named" },
  };
  if (!confirm) return { confirmed: false, plan, voided: [] as string[], failed: [] as string[] };
  const posture = await inspectPosture(client, "cleanup", "cleanup");
  if (!posture.safe) return { confirmed: true, refused: posture.checks.filter((c) => c.status === "fail"), plan, voided: [], failed: [] };
  const voided: string[] = [];
  const failed: string[] = [];
  for (const invoice of openInvoices) {
    const response = await client.call({ method: "POST", path: `/api/commercial/invoices/${invoice.id}/void`, body: { reason: "zz-sim cleanup" }, runId: "cleanup", scenario: "cleanup", step: `void-${invoice.id}`, write: true });
    if (response.ok) { invoice.voided = true; voided.push(invoice.id); } else failed.push(`${invoice.id}: HTTP ${response.status}`);
  }
  if (state.members.length) state.archived.push(...state.members.map((m) => m.subject).filter((s) => !state.archived.includes(s)));
  ledger.save();
  return { confirmed: true, plan, voided, failed };
}

export function formatRun(result: RunResult): string {
  const lines = [`${result.scenario} run ${result.runId}: ${result.status.toUpperCase()} (${result.writes} write(s))`];
  if (result.refusedBy) for (const c of result.refusedBy) lines.push(`  REFUSED: ${c.name}: ${c.detail}`);
  for (const step of result.steps) lines.push(`  [${step.outcome}] ${step.scenario}/${step.step}${step.status ? ` ${step.status}` : ""}${step.note ? ` - ${step.note}` : ""}`);
  if (result.stop) lines.push(`  STOP (${result.stop.kind}): ${result.stop.message}`);
  lines.push(`  log: ${result.logPath}`);
  return lines.join("\n");
}

export function formatDoctor(report: DoctorReport): string {
  const mark = { pass: "PASS", warn: "WARN", fail: "FAIL" } as const;
  const lines = report.checks.map((c) => `${mark[c.status]}  ${c.name}: ${c.detail}`);
  lines.push(report.postureSafe ? "posture: safe for simulation" : "posture: REFUSED - runs will not execute");
  return lines.join("\n");
}
