import { createHash } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import { secretsOf, type SimConfig } from "./config.ts";
import { NodeClient, type FetchLike } from "./http.ts";
import { Ledger } from "./ledger.ts";
import { EventLog } from "./log.ts";
import { exclusive } from "./mutex.ts";
import { doctor, inspectPosture, type Check, type DoctorReport } from "./posture.ts";
import { scrub } from "./redact.ts";
import { Run, StopRun, type StepRecord } from "./run.ts";
import { findScenario, runBody, scenarios } from "./scenarios/index.ts";
import { seg, expectId } from "./ids.ts";
import { clean, UNTRUSTED_NOTE } from "./untrusted.ts";
import type { NodeText } from "./nodetext.ts";

export interface RunRequest { chain?: string; reconcile?: boolean; scenario: string; count?: number; dryRun?: boolean; seed?: string; runId?: string; reason?: string }
export interface RunResult {
  runId: string;
  scenario: string;
  status: "ok" | "dry-run" | "stopped" | "refused" | "error";
  stop?: { kind: string; message: string; serverText?: NodeText };
  refusedBy?: Check[];
  writes: number;
  steps: StepRecord[];
  logPath: string;
}

interface Context { client: NodeClient; log: EventLog; ledger: Ledger }

function context(config: SimConfig, fetchImpl?: FetchLike): Context {
  const log = new EventLog(config.logPath, secretsOf(config), config.nodeOrigin);
  return { log, ledger: new Ledger(config.statePath, config.namespace), client: new NodeClient(config, log, fetchImpl) };
}

export async function runDoctor(config: SimConfig, fetchImpl?: FetchLike): Promise<DoctorReport> {
  return doctor(config, context(config, fetchImpl).client);
}

export function listScenarios() {
  return scenarios.map((s) => ({ name: s.name, summary: s.summary, principal: s.principal, credentials: s.credentials, gates: s.gates, needsGenesis: s.needsGenesis, routes: s.routes }));
}

/** Run id: explicit, else derived from --seed (so a repeated seed replays), else time based. */
export function deriveRunId(request: RunRequest): string {
  if (request.runId) return request.runId.replace(/[^A-Za-z0-9]/g, "").slice(0, 16) || "run";
  if (request.seed) return "s" + createHash("sha256").update(request.seed).digest("hex").slice(0, 10);
  return Date.now().toString(36);
}

/** Mutating entry point: serialised process-wide so the caps and the ledger stay exact under concurrent tool calls. */
export function runScenario(config: SimConfig, request: RunRequest, fetchImpl?: FetchLike): Promise<RunResult> {
  return exclusive(() => runScenarioLocked(config, request, fetchImpl));
}

async function runScenarioLocked(config: SimConfig, request: RunRequest, fetchImpl?: FetchLike): Promise<RunResult> {
  const scenario = findScenario(request.scenario);
  let runId = deriveRunId(request);
  if (request.reconcile) {
    // Resume the pending token run by its own run id: same idempotency key, so the node replays instead of minting again.
    const view = new Ledger(config.statePath, config.namespace).view();
    const pending = request.chain === "Simulated" ? view.simTokenPending : view.tokenPending;
    if (request.scenario !== "token" || !pending) return { runId, scenario: request.scenario, writes: 0, steps: [], logPath: config.logPath, status: "error", stop: { kind: "failed", message: "nothing to reconcile: only `token` has a pending claim, and none is recorded" } };
    runId = pending.runId;
  }
  const base = { runId, scenario: request.scenario, writes: 0, steps: [] as StepRecord[], logPath: config.logPath };
  if (!scenario) return { ...base, status: "error", stop: { kind: "failed", message: `Unknown scenario '${clean(request.scenario, 64)}'. Use azoa-sim list.` } };
  const { client, log, ledger } = context(config, fetchImpl);
  log.append({ runId, scenario: scenario.name, step: "run-start", method: "-", path: "-", status: "ledger", keyId: config.apiKeyId, reason: clean(request.reason ?? "cli", 200), note: `count=${request.count ?? 1} dryRun=${request.dryRun === true}` });

  // Posture gate: nothing else runs unless the node is a test-posture node.
  const posture = await inspectPosture(client, scenario.name, runId);
  if (!posture.safe) return { ...base, status: "refused", refusedBy: posture.checks.filter((c) => c.status === "fail") };

  if (request.chain !== undefined && request.chain !== "Algorand" && request.chain !== "Simulated") return { ...base, status: "error", stop: { kind: "failed", message: "--chain must be Algorand or Simulated" } };
  const chain = request.chain === "Simulated" ? "Simulated" : "Algorand";
  const count = Math.max(1, Math.min(request.count ?? 1, config.maxEventsPerRun));
  const run = new Run({
    config, client, ledger, log, runId, chain, dryRun: request.dryRun === true, count, seed: request.seed ?? "",
    fiat: posture.fiat === "unknown" && config.assumeFiatTest ? "test" : posture.fiat, ...(request.reason && { reason: clean(request.reason, 200) }),
    recheckPosture: async () => (await inspectPosture(client, scenario.name, runId)).safe,
  });
  try {
    const outcome = await runBody(run, scenario);
    const status = outcome.stop ? "stopped" : run.dryRun ? "dry-run" : "ok";
    return { ...base, status, ...(outcome.stop && { stop: outcome.stop }), writes: run.writesSent, steps: run.steps };
  } catch (error) {
    if (error instanceof StopRun) return { ...base, status: "stopped", stop: { kind: error.kind, message: scrub(error.message, secretsOf(config)), ...(error.serverText && { serverText: error.serverText }) }, writes: run.writesSent, steps: run.steps };
    return { ...base, status: "error", stop: { kind: "failed", message: clean(scrub(String(error), secretsOf(config))) }, writes: run.writesSent, steps: run.steps };
  }
}

export function simStatus(config: SimConfig) {
  const ledger = new Ledger(config.statePath, config.namespace).view();
  const writesByRun: Record<string, number> = {};
  let events = 0;
  if (existsSync(config.logPath)) {
    for (const line of readFileSync(config.logPath, "utf8").split("\n")) {
      if (!line) continue;
      events++;
      const row = JSON.parse(line);
      if (row.method !== "GET" && row.method !== "-" && typeof row.status === "number" && row.status < 300) writesByRun[row.runId] = (writesByRun[row.runId] ?? 0) + 1;
    }
  }
  const now = Date.now();
  const inWindow = (ms: number) => ledger.events.filter((e) => now - e.t < ms);
  return {
    node: config.nodeOrigin, namespace: config.namespace,
    members: ledger.members.length, token: ledger.token?.assetId ?? null, tokenPending: ledger.tokenPending ?? null, simulatedToken: ledger.simToken?.assetId ?? null, simulatedTokenPending: ledger.simTokenPending ?? null,
    ...(ledger.tokenPending?.uncertain ? { reconcile: "a token creation may have been sent without a definite answer: run `azoa-sim run token --reconcile` (resumes by idempotency key) before any new mint" } : {}),
    invoices: ledger.invoices.length, voidedInvoices: ledger.invoices.filter((i) => i.voided).length,
    window: { writesLastHour: inWindow(3_600_000).length, writesLast24h: inWindow(86_400_000).length, capPerHour: config.maxEventsPerHour, capPerDay: config.maxEventsPerDay },
    loggedEvents: events, writesByRun, logPath: config.logPath, statePath: config.statePath,
  };
}

/** Undo what the API allows (void open sim invoices); everything else is only marked archived in the local ledger. */
export function cleanup(config: SimConfig, request: { confirm: boolean; reason?: string }, fetchImpl?: FetchLike) {
  return exclusive(() => cleanupLocked(config, request, fetchImpl));
}

async function cleanupLocked(config: SimConfig, request: { confirm: boolean; reason?: string }, fetchImpl?: FetchLike) {
  const { client, ledger, log } = context(config, fetchImpl);
  const state = ledger.view();
  const openInvoices = state.invoices.filter((i) => !i.voided);
  const plan = {
    voidInvoices: openInvoices.map((i) => i.id),
    archiveOnly: { members: state.members.map((m) => m.subject), token: state.token?.assetId ?? null, note: "no API removes users, wallets, tokens, allocations or payment requests; they stay on the testnet node, zz-sim- named" },
  };
  if (!request.confirm) return { confirmed: false, plan, voided: [] as string[], failed: [] as string[] };
  const reason = clean(request.reason ?? "", 200);
  if (!reason) return { confirmed: false, plan, voided: [] as string[], failed: [] as string[], refused: "cleanup needs a non-empty reason along with confirm" };
  log.append({ runId: "cleanup", scenario: "cleanup", step: "cleanup-start", method: "-", path: "-", status: "ledger", keyId: config.apiKeyId, reason });
  const posture = await inspectPosture(client, "cleanup", "cleanup");
  if (!posture.safe) return { confirmed: true, refused: "node is not on a test posture", refusedBy: posture.checks.filter((c) => c.status === "fail"), plan, voided: [], failed: [] };
  const voided: string[] = [];
  const failed: string[] = [];
  for (const invoice of openInvoices) {
    const id = expectId("safe", invoice.id, "invoice");
    // Same reservation path as runs: a void is a write event and counts against the rolling caps.
    const refusal = ledger.tryReserve("cleanup", 0n, { perHour: config.maxEventsPerHour, perDay: config.maxEventsPerDay, amountPerHour: config.maxAmountPerHour, amountPerDay: config.maxAmountPerDay });
    if (refusal) { failed.push(`${id}: ${refusal}`); break; }
    const response = await client.call({ method: "POST", path: `/api/commercial/invoices/${seg(id)}/void`, body: { reason: "zz-sim cleanup" }, runId: "cleanup", scenario: "cleanup", step: `void-${id}`, write: true, reason });
    const settle = (mark: boolean) => ledger.mutate((d) => { const row = d.invoices.find((i) => i.id === id); if (row && mark) row.voided = true; });
    if (response.ok) { settle(true); voided.push(id); } else if (response.status === 409) settle(true); else failed.push(`${id}: HTTP ${response.status}`);
  }
  ledger.mutate((d) => { for (const m of d.members) if (!d.archived.includes(m.subject)) d.archived.push(m.subject); });
  return { confirmed: true, plan, voided, failed };
}

const line = (check: Check): string => `${{ pass: "PASS", warn: "WARN", fail: "FAIL" }[check.status]}  ${check.name}: ${check.detail}${check.serverText ? ` ${check.serverText}` : ""}`;
const WRAPPED = /<untrusted_server_text>/;

export function formatRun(result: RunResult): string {
  const lines = [`${result.scenario} run ${result.runId}: ${result.status.toUpperCase()} (${result.writes} write(s))`];
  const tag = (text: NodeText | undefined) => (text ? ` ${text}` : "");
  if (result.refusedBy) for (const c of result.refusedBy) lines.push(`  REFUSED: ${line(c)}`);
  for (const step of result.steps) lines.push(`  [${step.outcome}] ${step.scenario}/${step.step}${step.status ? ` ${step.status}` : ""}${step.note ? ` - ${step.note}` : ""}${tag(step.serverText)}`);
  if (result.stop) lines.push(`  STOP (${result.stop.kind}): ${result.stop.message}${tag(result.stop.serverText)}`);
  lines.push(`  log: ${result.logPath}`);
  if (WRAPPED.test(lines.join("\n"))) lines.push(`  note: ${UNTRUSTED_NOTE}`);
  return lines.join("\n");
}

export function formatDoctor(report: DoctorReport): string {
  const lines = report.checks.map(line);
  lines.push(report.postureSafe ? "posture: safe for simulation" : "posture: REFUSED - runs will not execute");
  if (WRAPPED.test(lines.join("\n"))) lines.push(`note: ${UNTRUSTED_NOTE}`);
  return lines.join("\n");
}
