import type { SimConfig } from "./config.ts";
import type { EventLog } from "./log.ts";
import { scrub } from "./redact.ts";

export interface NodeResponse {
  status: number;
  ok: boolean;
  body: unknown;
  /** Envelope `result` when present, else the body itself. */
  result: any;
  message: string;
  code: string | undefined;
}

export interface CallOptions {
  method: "GET" | "POST" | "PUT" | "DELETE";
  path: string;
  body?: unknown;
  idempotencyKey?: string;
  runId: string;
  scenario: string;
  step: string;
  /** false for reads and preview-only calls; they never count against the event cap. */
  write: boolean;
  anonymous?: boolean;
}

export type FetchLike = typeof fetch;

/** The only place the API key is attached to a request; the key never reaches the log or any result. */
export class NodeClient {
  private readonly config: SimConfig;
  private readonly log: EventLog;
  private readonly fetchImpl: FetchLike;
  constructor(config: SimConfig, log: EventLog, fetchImpl: FetchLike = fetch) {
    this.config = config;
    this.log = log;
    this.fetchImpl = fetchImpl;
  }

  async call(options: CallOptions): Promise<NodeResponse> {
    const headers: Record<string, string> = { Accept: "application/json" };
    if (!options.anonymous) headers["X-Api-Key"] = this.config.apiKey;
    if (options.body !== undefined) headers["Content-Type"] = "application/json";
    if (options.idempotencyKey) headers["Idempotency-Key"] = options.idempotencyKey;
    const started = Date.now();
    let status = 0;
    let text = "";
    try {
      const response = await this.fetchImpl(this.config.nodeUrl + options.path, {
        method: options.method,
        headers,
        body: options.body === undefined ? undefined : JSON.stringify(options.body),
        signal: AbortSignal.timeout(45_000),
      });
      status = response.status;
      text = await response.text();
    } catch (error) {
      this.log.append({ ...this.base(options), status: "error", note: scrub(String(error), [this.config.apiKey]) });
      return { status: 0, ok: false, body: null, result: null, message: "network error", code: "NETWORK" };
    }
    let body: any = null;
    try { body = text ? JSON.parse(text) : null; } catch { body = text; }
    this.log.append({ ...this.base(options), status, ms: Date.now() - started });
    const envelope = body && typeof body === "object" ? body : {};
    const message = typeof envelope.message === "string" ? envelope.message : typeof body === "string" ? body.slice(0, 200) : "";
    return {
      status,
      ok: status >= 200 && status < 300 && envelope.isError !== true,
      body,
      result: envelope.result !== undefined ? envelope.result : body,
      message: scrub(message, [this.config.apiKey]),
      code: typeof envelope.code === "string" ? envelope.code : undefined,
    };
  }

  private base(options: CallOptions) {
    return {
      runId: options.runId, scenario: options.scenario, step: options.step, method: options.method,
      path: options.path, keyId: this.config.apiKeyId, idempotencyKey: options.idempotencyKey,
    };
  }
}
