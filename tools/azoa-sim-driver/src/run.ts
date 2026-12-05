import { createHash } from "node:crypto";
import type { Principal, SimConfig } from "./config.ts";
import { MissingCredential, type CallOptions, type NodeClient, type NodeResponse } from "./http.ts";
import type { Ledger } from "./ledger.ts";
import type { EventLog } from "./log.ts";
import { StopRun, type StopKind } from "./run-errors.ts";
import { NodeText, ident, ours, say, textAt, type Say } from "./nodetext.ts";

export { StopRun, type StopKind } from "./run-errors.ts";

export type StepOutcome = "ok" | "replayed" | "dry-run" | "skipped" | "failed";
/** `note` is driver-authored; `serverText` is node-originated and must be shown as untrusted. */
export interface StepRecord { scenario: string; step: string; method: string; path: string; outcome: StepOutcome; status?: number; note?: Say; serverText?: NodeText }

const UNFUNDED = /insufficient|underfunded|not funded|below minimum balance|overspend|account .* does not exist/i;
const POSTURE_RECHECK_MS = 30_000;

/** Turns an HTTP failure into the stop kind and a message an operator can act on. */
export function classify(response: NodeResponse, step: string): StopRun {
  const stop = classifyKind(response, step);
  stop.httpStatus = response.status;
  return stop;
}

function classifyKind(response: NodeResponse, step: string): StopRun {
  const s = ours(ident(step));
  const server = response.code ? say`${response.message} [${response.code}]` : undefined;
  const text = response.message;
  if (response.status === 0) return new StopRun("unavailable", say`${s}: node unreachable`);
  if (response.code && response.plainMessage.startsWith("redirect refused")) return new StopRun("failed", say`${s}: the node answered with a redirect (HTTP ${response.status}); refused`);
  if (response.status === 401) return new StopRun("auth", say`${s}: API key rejected (401)`);
  if (response.status === 402 || UNFUNDED.test(response.plainMessage)) {
    return new StopRun("reserve_not_funded", say`${s}: reserve not funded (HTTP ${response.status}). Fund the platform reserve testnet account, then re-run.`, text);
  }
  if (response.status === 429) return new StopRun("rate_limited", say`${s}: rate limited (429); stopping instead of retrying`);
  if (response.status === 403) return new StopRun("gated", response.plainMessage ? say`${s}: refused by a gate (403)` : say`${s}: refused by a gate (403); no message from the node, usually a missing key/signing scope or consent`, text);
  if (response.status === 503) return new StopRun("unavailable", say`${s}: unavailable on this node (503)`, text);
  void server;
  return new StopRun("failed", say`${s}: HTTP ${response.status}`, text);
}

export interface WriteSpec {
  step: string;
  method: "POST" | "PUT" | "DELETE";
  path: string;
  body?: unknown;
  /** Send a derived Idempotency-Key header. */
  idempotent?: boolean;
  /** Fields of the response worth keeping for later steps and for replay; never secrets. */
  keep?: (result: any) => Record<string, unknown>;
  /** Credential for this step; defaults to the tenant key. */
  principal?: Principal;
  /** Base units moved by this event; counts toward the persistent amount windows. */
  amount?: bigint;
  /**
   * For routes with no server-side idempotency: a pending marker is written BEFORE sending; if a previous attempt
   * left one, the list is read back first and an existing record (matched by the value the driver sent) is adopted.
   */
  reconcile?: { listPath: string; correlation: string; find: (rows: any[]) => any };
  /** Called right after the step is recorded, so created ids are never lost to a later failure. */
  onRecorded?: (kept: Record<string, unknown>) => void;
}

export interface RunOptions {
  config: SimConfig;
  client: NodeClient;
  ledger: Ledger;
  log: EventLog;
  runId: string;
  dryRun: boolean;
  count: number;
  seed: string;
  /** Rail the scenario targets: the live Algorand testnet or the node's Simulated rail. */
  chain?: "Algorand" | "Simulated";
  reason?: string;
  /** Fiat environment the node stated at posture time. */
  fiat?: "test" | "unknown" | "other";
  /** Re-reads posture; the run stops if the node is no longer test-posture. */
  recheckPosture?: () => Promise<boolean>;
}

export class Run {
  readonly config: SimConfig;
  readonly ledger: Ledger;
  readonly runId: string;
  readonly dryRun: boolean;
  count: number;
  readonly seed: string;
  readonly chain: "Algorand" | "Simulated";
  scenario = "";
  readonly fiat: "test" | "unknown" | "other";
  writesSent = 0;
  readonly steps: StepRecord[] = [];
  private readonly client: NodeClient;
  private readonly log: EventLog;
  private readonly reason: string | undefined;
  private readonly recheckPosture: (() => Promise<boolean>) | undefined;
  private lastPostureAt = Date.now();
  private lastWrite: NodeResponse | undefined;
  lastWriteStatus: number | undefined;

  /** Untrusted text of a field in the most recent write response (empty when the step was replayed). */
  lastWriteText(...path: (string | number)[]): NodeText { return this.lastWrite ? textAt(this.lastWrite.texts, ...path) : new NodeText(""); }

  constructor(options: RunOptions) {
    this.config = options.config;
    this.client = options.client;
    this.ledger = options.ledger;
    this.log = options.log;
    this.runId = options.runId;
    this.dryRun = options.dryRun;
    this.count = options.count;
    this.seed = options.seed;
    this.chain = options.chain ?? "Algorand";
    this.reason = options.reason;
    this.fiat = options.fiat ?? "unknown";
    this.recheckPosture = options.recheckPosture;
  }

  /** Deterministic zz-sim- name: the run id plus a kind and ordinal. */
  name(kind: string, ordinal: number): string {
    return `zz-sim-${this.runId}-${kind}${ordinal}`;
  }

  /** Idempotency key = f(run id, scenario, step): the same run replays, a new run id is a new event. */
  idempotencyKey(step: string): string {
    const readable = `zz-sim-${this.runId}-${this.scenario}-${step}`;
    return readable.length <= 120 ? readable : `zz-sim-${createHash("sha256").update(readable).digest("hex").slice(0, 48)}`;
  }

  /** Stable GUID for bodies that need a request id (same derivation, so retries repeat it). */
  requestGuid(step: string): string {
    const hex = createHash("sha256").update(this.idempotencyKey(step)).digest("hex");
    return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-4${hex.slice(13, 16)}-8${hex.slice(17, 20)}-${hex.slice(20, 32)}`;
  }

  /** Per-event amount cap in base units. */
  checkAmount(amount: string | bigint): bigint {
    const value = typeof amount === "bigint" ? amount : BigInt(amount);
    if (value > this.config.maxAmount) {
      throw new StopRun("capped", say`Amount ${value} exceeds AZOA_SIM_MAX_AMOUNT (${this.config.maxAmount}).`);
    }
    return value;
  }

  record(step: string, outcome: StepOutcome, method: string, path: string, status?: number, note?: Say, serverText?: NodeText): void {
    this.steps.push({ scenario: this.scenario, step, method, path, outcome, ...(status !== undefined && { status }), ...(note && { note }), ...(serverText && { serverText }) });
  }

  skip(step: string, reason: Say, kind: StopKind = "needs_member_session"): void {
    this.record(step, "skipped", "-", "-", undefined, say`${ours(kind)}: ${ours(reason)}`);
  }

  /** Posture is re-read before the first write of a scenario and at most every 30s after, not once per run. */
  async ensurePosture(force = false): Promise<void> {
    if (!this.recheckPosture || this.dryRun) return;
    if (!force && Date.now() - this.lastPostureAt < POSTURE_RECHECK_MS) return;
    this.lastPostureAt = Date.now();
    if (!(await this.recheckPosture())) throw new StopRun("posture", say`The node no longer reports a test posture; stopping before any further write.`);
  }

  /** A state-changing call. Replays from the ledger, honours dry-run and every cap, then sends. */
  async write(spec: WriteSpec): Promise<Record<string, unknown>> {
    const ledgerKey = `${this.runId}|${this.scenario}|${spec.step}`;
    const logBase = { runId: this.runId, scenario: this.scenario, step: spec.step, method: spec.method, path: spec.path, keyId: this.config.apiKeyId };
    const stored = this.ledger.step(ledgerKey);
    if (stored) {
      this.log.append({ ...logBase, status: "ledger", ...(this.reason && { reason: this.reason }) });
      this.record(spec.step, "replayed", spec.method, spec.path);
      return stored;
    }
    if (this.dryRun) {
      this.log.append({ ...logBase, status: "dry-run" });
      this.record(spec.step, "dry-run", spec.method, spec.path);
      return { dryRun: true };
    }
    if (spec.reconcile && this.ledger.hasPending(ledgerKey)) {
      const listed = await this.read(`${spec.step}-reconcile`, spec.reconcile.listPath, { principal: spec.principal });
      const rows = Array.isArray(listed?.result) ? listed.result : [];
      const envelope: any = listed?.body ?? {};
      // A partial list cannot prove absence: fail closed rather than re-send.
      if (envelope.truncated === true || envelope.hasMore === true || envelope.nextCursor || envelope.nextOffset != null || rows.length >= 500) {
        throw new StopRun("failed", say`${ours(ident(spec.step))}: the list read-back may be truncated, so the earlier attempt cannot be ruled out; not re-sending`);
      }
      const found = spec.reconcile.find(rows);
      if (found) {
        const kept = spec.keep ? spec.keep(found) : {};
        this.ledger.recordStep(ledgerKey, kept);
        spec.onRecorded?.(kept);
        this.record(spec.step, "replayed", spec.method, spec.path, undefined, say`an earlier attempt had already created it; adopted instead of re-sending`);
        return kept;
      }
    }
    await this.ensurePosture();
    // No await between this check and the increment below, so parallel lanes cannot overshoot the per-run cap.
    if (this.writesSent >= this.config.maxEventsPerRun) {
      throw new StopRun("capped", say`Event cap reached (AZOA_SIM_MAX_EVENTS_PER_RUN=${this.config.maxEventsPerRun}); stopped before ${ours(ident(spec.step))}.`);
    }
    // Rolling-window caps persist across runs and tool calls; the reservation is atomic with the check.
    const refusal = this.ledger.tryReserve(this.runId, spec.amount ?? 0n, {
      perHour: this.config.maxEventsPerHour, perDay: this.config.maxEventsPerDay,
      amountPerHour: this.config.maxAmountPerHour, amountPerDay: this.config.maxAmountPerDay,
    });
    if (refusal) throw new StopRun("capped", say`${ours(refusal)}; stopped before ${ours(ident(spec.step))}.`);
    this.writesSent += 1;
    if (spec.reconcile) this.ledger.markPending(ledgerKey, spec.reconcile.correlation);
    await this.pace();
    const response = await this.send({
      method: spec.method, path: spec.path, body: spec.body, runId: this.runId, scenario: this.scenario, step: spec.step,
      write: true, ...(this.reason && { reason: this.reason }), ...(spec.principal && { principal: spec.principal }),
      ...(spec.idempotent && { idempotencyKey: this.idempotencyKey(spec.step) }),
    });
    if (!response.ok) {
      this.record(spec.step, "failed", spec.method, spec.path, response.status, undefined, response.message);
      throw classify(response, spec.step);
    }
    this.lastWrite = response;
    this.lastWriteStatus = response.status;
    const kept = spec.keep ? spec.keep(response.result) : {};
    this.ledger.recordStep(ledgerKey, kept);
    spec.onRecorded?.(kept);
    this.record(spec.step, "ok", spec.method, spec.path, response.status);
    return kept;
  }

  /** A read (or preview-only POST): never counted, sent even when the run is otherwise a replay. Skipped in dry-run. */
  async read(step: string, path: string, options: { method?: "GET" | "POST"; body?: unknown; tolerate?: boolean; principal?: Principal | undefined } = {}): Promise<NodeResponse | undefined> {
    const method = options.method ?? "GET";
    if (this.dryRun) {
      this.record(step, "dry-run", method, path);
      return undefined;
    }
    if (method === "POST") await this.pace(); // a preview is a financial-route request too
    const response = await this.send({ method, path, body: options.body, runId: this.runId, scenario: this.scenario, step, write: false, ...(options.principal && { principal: options.principal }) });
    if (!response.ok) {
      this.record(step, "failed", method, path, response.status, undefined, response.message);
      if (options.tolerate) return response;
      throw classify(response, step);
    }
    this.record(step, "ok", method, path, response.status);
    return response;
  }

  /** Spaces financial-route requests (writes and previews) by the pace, which is longer on the Simulated rail's 30/min limit. */
  private nextSlot = 0;
  private async pace(): Promise<void> {
    const gap = this.chain === "Simulated" ? Math.max(this.config.paceMs, this.config.simPaceMs) : this.config.paceMs;
    const wait = this.nextSlot - Date.now();
    this.nextSlot = Math.max(Date.now(), this.nextSlot) + gap;
    if (wait > 0 && gap > 0) await new Promise((done) => setTimeout(done, wait));
  }

  /** A missing second credential becomes a clear gated stop, not a crash. */
  private async send(options: CallOptions): Promise<NodeResponse> {
    try {
      return await this.client.call(options);
    } catch (error) {
      if (error instanceof MissingCredential) throw new StopRun("gated", say`${ours(ident(options.step))}: no on-chain key; run azoa-sim setup (or set AZOA_ONCHAIN_KEY_FILE)`);
      throw error;
    }
  }

  /** Asserts an observable outcome after a step; a mismatch is a failed run, not a warning. */
  verify(step: string, condition: boolean, what: Say): void {
    if (!condition) {
      this.record(`${step}:verify`, "failed", "-", "-", undefined, what);
      throw new StopRun("failed", say`${ours(ident(step))}: read-back mismatch: ${ours(what)}`);
    }
  }

  /** Bounded concurrency; the first StopRun wins after in-flight work settles. */
  async parallel<T>(items: readonly T[], limit: number, work: (item: T, index: number) => Promise<void>): Promise<void> {
    let next = 0;
    let failure: unknown;
    const lane = async () => {
      while (failure === undefined) {
        const index = next++;
        if (index >= items.length) return;
        try { await work(items[index] as T, index); } catch (error) { failure ??= error; }
      }
    };
    await Promise.all(Array.from({ length: Math.min(limit, items.length) }, lane));
    if (failure !== undefined) throw failure;
  }
}
