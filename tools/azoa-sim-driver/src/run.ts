import { createHash } from "node:crypto";
import type { Principal, SimConfig } from "./config.ts";
import { MissingCredential, type CallOptions, type NodeClient, type NodeResponse } from "./http.ts";
import type { Ledger } from "./ledger.ts";
import type { EventLog } from "./log.ts";
import { StopRun, type StopKind } from "./run-errors.ts";

export { StopRun, type StopKind } from "./run-errors.ts";

export type StepOutcome = "ok" | "replayed" | "dry-run" | "skipped" | "failed";
/** `note` is driver-authored; `serverText` is node-originated and must be shown as untrusted. */
export interface StepRecord { scenario: string; step: string; method: string; path: string; outcome: StepOutcome; status?: number; note?: string; serverText?: string }

const UNFUNDED = /insufficient|underfunded|not funded|below minimum balance|overspend|account .* does not exist/i;
const POSTURE_RECHECK_MS = 30_000;

/** Turns an HTTP failure into the stop kind and a message an operator can act on. */
export function classify(response: NodeResponse, step: string): StopRun {
  const server = `${response.message}${response.code ? ` [${response.code}]` : ""}`;
  if (response.status === 0) return new StopRun("unavailable", `${step}: node unreachable`);
  if (response.code === "REDIRECT") return new StopRun("failed", `${step}: the node answered with a redirect (HTTP ${response.status}); refused`);
  if (response.status === 401) return new StopRun("auth", `${step}: API key rejected (401)`);
  if (response.status === 402 || UNFUNDED.test(response.message)) {
    return new StopRun("reserve_not_funded", `${step}: reserve not funded (HTTP ${response.status}). Fund the platform reserve testnet account, then re-run.`, server);
  }
  if (response.status === 429) return new StopRun("rate_limited", `${step}: rate limited (429); stopping instead of retrying`);
  if (response.status === 403) return new StopRun("gated", `${step}: refused by a gate (403)${response.message ? "" : "; no message from the node, usually a missing key/signing scope or consent"}`, server || undefined);
  if (response.status === 503) return new StopRun("unavailable", `${step}: unavailable on this node (503)`, server || undefined);
  return new StopRun("failed", `${step}: HTTP ${response.status}`, server || undefined);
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
  scenario = "";
  readonly fiat: "test" | "unknown" | "other";
  writesSent = 0;
  readonly steps: StepRecord[] = [];
  private readonly client: NodeClient;
  private readonly log: EventLog;
  private readonly reason: string | undefined;
  private readonly recheckPosture: (() => Promise<boolean>) | undefined;
  private lastPostureAt = Date.now();

  constructor(options: RunOptions) {
    this.config = options.config;
    this.client = options.client;
    this.ledger = options.ledger;
    this.log = options.log;
    this.runId = options.runId;
    this.dryRun = options.dryRun;
    this.count = options.count;
    this.seed = options.seed;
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
      throw new StopRun("capped", `Amount ${value} exceeds AZOA_SIM_MAX_AMOUNT (${this.config.maxAmount}).`);
    }
    return value;
  }

  record(step: string, outcome: StepOutcome, method: string, path: string, status?: number, note?: string, serverText?: string): void {
    this.steps.push({ scenario: this.scenario, step, method, path, outcome, ...(status !== undefined && { status }), ...(note && { note }), ...(serverText && { serverText }) });
  }

  skip(step: string, reason: string, kind: StopKind = "needs_member_session"): void {
    this.record(step, "skipped", "-", "-", undefined, `${kind}: ${reason}`);
  }

  /** Posture is re-read before the first write of a scenario and at most every 30s after, not once per run. */
  async ensurePosture(force = false): Promise<void> {
    if (!this.recheckPosture || this.dryRun) return;
    if (!force && Date.now() - this.lastPostureAt < POSTURE_RECHECK_MS) return;
    this.lastPostureAt = Date.now();
    if (!(await this.recheckPosture())) throw new StopRun("posture", "The node no longer reports a test posture; stopping before any further write.");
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
      const found = spec.reconcile.find(rows);
      if (found) {
        const kept = spec.keep ? spec.keep(found) : {};
        this.ledger.recordStep(ledgerKey, kept);
        spec.onRecorded?.(kept);
        this.record(spec.step, "replayed", spec.method, spec.path, undefined, "an earlier attempt had already created it; adopted instead of re-sending");
        return kept;
      }
    }
    if (this.writesSent >= this.config.maxEventsPerRun) {
      throw new StopRun("capped", `Event cap reached (AZOA_SIM_MAX_EVENTS_PER_RUN=${this.config.maxEventsPerRun}); stopped before ${spec.step}.`);
    }
    await this.ensurePosture();
    // Rolling-window caps persist across runs and tool calls; the reservation is atomic with the check.
    const refusal = this.ledger.tryReserve(this.runId, spec.amount ?? 0n, {
      perHour: this.config.maxEventsPerHour, perDay: this.config.maxEventsPerDay,
      amountPerHour: this.config.maxAmountPerHour, amountPerDay: this.config.maxAmountPerDay,
    });
    if (refusal) throw new StopRun("capped", `${refusal}; stopped before ${spec.step}.`);
    this.writesSent += 1;
    if (spec.reconcile) this.ledger.markPending(ledgerKey, spec.reconcile.correlation);
    if (this.writesSent > 1 && this.config.paceMs > 0) await new Promise((done) => setTimeout(done, this.config.paceMs));
    const response = await this.send({
      method: spec.method, path: spec.path, body: spec.body, runId: this.runId, scenario: this.scenario, step: spec.step,
      write: true, ...(this.reason && { reason: this.reason }), ...(spec.principal && { principal: spec.principal }),
      ...(spec.idempotent && { idempotencyKey: this.idempotencyKey(spec.step) }),
    });
    if (!response.ok) {
      this.record(spec.step, "failed", spec.method, spec.path, response.status, undefined, response.message);
      throw classify(response, spec.step);
    }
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
    const response = await this.send({ method, path, body: options.body, runId: this.runId, scenario: this.scenario, step, write: false, ...(options.principal && { principal: options.principal }) });
    if (!response.ok) {
      this.record(step, "failed", method, path, response.status, undefined, response.message);
      if (options.tolerate) return response;
      throw classify(response, step);
    }
    this.record(step, "ok", method, path, response.status);
    return response;
  }

  /** A missing second credential becomes a clear gated stop, not a crash. */
  private async send(options: CallOptions): Promise<NodeResponse> {
    try {
      return await this.client.call(options);
    } catch (error) {
      if (error instanceof MissingCredential) throw new StopRun("gated", `${options.step}: ${error.message}`);
      throw error;
    }
  }

  /** Asserts an observable outcome after a step; a mismatch is a failed run, not a warning. */
  verify(step: string, condition: boolean, what: string): void {
    if (!condition) {
      this.record(`${step}:verify`, "failed", "-", "-", undefined, what);
      throw new StopRun("failed", `${step}: read-back mismatch: ${what}`);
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
