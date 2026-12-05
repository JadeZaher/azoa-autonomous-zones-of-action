import { createHash } from "node:crypto";
import type { SimConfig } from "./config.ts";
import type { NodeClient, NodeResponse } from "./http.ts";
import type { EventLog } from "./log.ts";
import type { Ledger } from "./ledger.ts";

export type StopKind =
  | "reserve_not_funded" | "capped" | "auth" | "rate_limited"   // fatal: end the whole run
  | "gated" | "unavailable" | "needs_member_session" | "failed"; // end only the current scenario

const FATAL: ReadonlySet<StopKind> = new Set(["reserve_not_funded", "capped", "auth", "rate_limited"]);

export class StopRun extends Error {
  readonly kind: StopKind;
  constructor(kind: StopKind, message: string) {
    super(message);
    this.kind = kind;
  }
  get fatal(): boolean { return FATAL.has(this.kind); }
}

export type StepOutcome = "ok" | "replayed" | "dry-run" | "skipped" | "failed";
export interface StepRecord { scenario: string; step: string; method: string; path: string; outcome: StepOutcome; status?: number; note?: string }

const UNFUNDED = /insufficient|underfunded|not funded|below minimum balance|overspend|account .* does not exist/i;

/** Turns an HTTP failure into the stop kind and a message an operator can act on. */
export function classify(response: NodeResponse, step: string): StopRun {
  const detail = `${response.message || "no message"}${response.code ? ` [${response.code}]` : ""}`;
  if (response.status === 0) return new StopRun("unavailable", `${step}: node unreachable`);
  if (response.status === 401) return new StopRun("auth", `${step}: API key rejected (401)`);
  if (response.status === 402 || UNFUNDED.test(response.message)) {
    return new StopRun("reserve_not_funded", `${step}: reserve not funded (${response.status}): ${detail}. Fund the platform reserve testnet account, then re-run.`);
  }
  if (response.status === 429) return new StopRun("rate_limited", `${step}: rate limited (429); stopping instead of retrying`);
  if (response.status === 403) return new StopRun("gated", `${step}: refused by a gate (403): ${response.message ? detail : "no message from the node, usually a missing key/signing scope or consent"}`);
  if (response.status === 503) return new StopRun("unavailable", `${step}: unavailable on this node (503): ${detail}`);
  return new StopRun("failed", `${step}: HTTP ${response.status}: ${detail}`);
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
}

export class Run {
  readonly config: SimConfig;
  readonly ledger: Ledger;
  readonly runId: string;
  readonly dryRun: boolean;
  count: number;
  readonly seed: string;
  scenario = "";
  writesSent = 0;
  readonly steps: StepRecord[] = [];
  private readonly client: NodeClient;
  private readonly log: EventLog;

  constructor(options: RunOptions) {
    this.config = options.config;
    this.client = options.client;
    this.ledger = options.ledger;
    this.log = options.log;
    this.runId = options.runId;
    this.dryRun = options.dryRun;
    this.count = options.count;
    this.seed = options.seed;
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

  record(step: string, outcome: StepOutcome, method: string, path: string, status?: number, note?: string): void {
    this.steps.push({ scenario: this.scenario, step, method, path, outcome, ...(status !== undefined && { status }), ...(note && { note }) });
  }

  skip(step: string, reason: string, kind: StopKind = "needs_member_session"): void {
    this.record(step, "skipped", "-", "-", undefined, `${kind}: ${reason}`);
  }

  /** A state-changing call. Replays from the ledger, honours dry-run and the event cap, then sends. */
  async write(spec: WriteSpec): Promise<Record<string, unknown>> {
    const ledgerKey = `${this.runId}|${this.scenario}|${spec.step}`;
    const stored = this.ledger.step(ledgerKey);
    if (stored) {
      this.log.append({ runId: this.runId, scenario: this.scenario, step: spec.step, method: spec.method, path: spec.path, status: "ledger", keyId: this.config.apiKeyId });
      this.record(spec.step, "replayed", spec.method, spec.path);
      return stored;
    }
    if (this.dryRun) {
      this.log.append({ runId: this.runId, scenario: this.scenario, step: spec.step, method: spec.method, path: spec.path, status: "dry-run", keyId: this.config.apiKeyId });
      this.record(spec.step, "dry-run", spec.method, spec.path);
      return { dryRun: true };
    }
    if (this.writesSent >= this.config.maxEventsPerRun) {
      throw new StopRun("capped", `Event cap reached (AZOA_SIM_MAX_EVENTS_PER_RUN=${this.config.maxEventsPerRun}); stopped before ${spec.step}.`);
    }
    this.writesSent += 1;
    if (this.writesSent > 1 && this.config.paceMs > 0) await new Promise((done) => setTimeout(done, this.config.paceMs));
    const response = await this.client.call({
      method: spec.method, path: spec.path, body: spec.body, runId: this.runId, scenario: this.scenario, step: spec.step,
      write: true, ...(spec.idempotent && { idempotencyKey: this.idempotencyKey(spec.step) }),
    });
    if (!response.ok) {
      this.record(spec.step, "failed", spec.method, spec.path, response.status, response.message);
      throw classify(response, spec.step);
    }
    const kept = spec.keep ? spec.keep(response.result) : {};
    this.ledger.recordStep(ledgerKey, kept);
    this.record(spec.step, "ok", spec.method, spec.path, response.status);
    return kept;
  }

  /** A read (or preview-only POST): never counted, sent even when the run is otherwise a replay. Skipped in dry-run. */
  async read(step: string, path: string, options: { method?: "GET" | "POST"; body?: unknown; tolerate?: boolean } = {}): Promise<NodeResponse | undefined> {
    const method = options.method ?? "GET";
    if (this.dryRun) {
      this.record(step, "dry-run", method, path);
      return undefined;
    }
    const response = await this.client.call({ method, path, body: options.body, runId: this.runId, scenario: this.scenario, step, write: false });
    if (!response.ok) {
      this.record(step, "failed", method, path, response.status, response.message);
      if (options.tolerate) return response;
      throw classify(response, step);
    }
    this.record(step, "ok", method, path, response.status);
    return response;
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
