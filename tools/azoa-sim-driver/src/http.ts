import { secretsOf, type Principal, type SimConfig } from "./config.ts";
import type { EventLog } from "./log.ts";
import { scrub } from "./redact.ts";
import { clean } from "./untrusted.ts";
import { NodeText, textAt, wrapNodeStrings } from "./nodetext.ts";

export interface NodeResponse {
  status: number;
  ok: boolean;
  body: unknown;
  /** Envelope `result` when present, else the body itself. */
  result: any;
  /** The node's message, as untrusted text (render freely: it can only print wrapped). */
  message: NodeText;
  /** The same message, cleaned, for classification logic only; never render it. */
  plainMessage: string;
  code: NodeText | undefined;
  /** Deep copy of `result` with every string as NodeText: the only form scenarios may render. */
  texts: unknown;
  /** Navigate `texts`. */
  text(...path: (string | number)[]): NodeText;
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
  /** Which API key signs the call (default: the tenant key). */
  principal?: Principal;
  /** First-party session token (setup only); sent as Bearer, never logged. */
  session?: string;
  /** Operator-supplied justification, written to the log. */
  reason?: string;
}

export class MissingCredential extends Error {}
export type FetchLike = typeof fetch;

/** The only place a credential is attached to a request; it never reaches the log or any result. */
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
    // Origin pin: the path must be a plain absolute path on the configured node, never a URL or protocol-relative.
    if (!options.path.startsWith("/") || options.path.startsWith("//") || options.path.includes("\\")) throw new Error("request path refused");
    const url = new URL(options.path, this.config.nodeOrigin);
    if (url.origin !== this.config.nodeOrigin) throw new Error("request would leave the configured node origin");
    const headers: Record<string, string> = { Accept: "application/json" };
    const secrets = secretsOf(this.config, options.session ? [options.session] : []);
    if (options.session) headers.Authorization = `Bearer ${options.session}`;
    else if (!options.anonymous) headers["X-Api-Key"] = this.keyFor(options.principal);
    if (options.body !== undefined) headers["Content-Type"] = "application/json";
    if (options.idempotencyKey) headers["Idempotency-Key"] = options.idempotencyKey;
    const started = Date.now();
    let status = 0;
    let text = "";
    try {
      // redirect:"manual": a 3xx would forward X-Api-Key cross-origin (and a 307 replays the body), so it is an error.
      const response = await this.fetchImpl(url, {
        method: options.method,
        headers,
        body: options.body === undefined ? undefined : JSON.stringify(options.body),
        redirect: "manual",
        signal: AbortSignal.timeout(45_000),
      });
      status = response.status;
      text = await response.text();
    } catch (error) {
      this.log.append({ ...this.base(options), status: "error", note: scrub(String(error), secrets) });
      return this.shape(0, false, null, null, "network error", "NETWORK");
    }
    this.log.append({ ...this.base(options), status, ms: Date.now() - started });
    if (status >= 300 && status < 400) {
      return this.shape(status, false, null, null, "redirect refused (3xx responses are never followed)", "REDIRECT");
    }
    let body: any = null;
    try { body = text ? JSON.parse(text) : null; } catch { body = text; }
    const envelope = body && typeof body === "object" ? body : {};
    const message = typeof envelope.message === "string" ? envelope.message : typeof body === "string" ? body : "";
    const result = envelope.result !== undefined ? envelope.result : body;
    const cleaned = clean(scrub(message, secrets));
    const ok = status >= 200 && status < 300 && envelope.isError !== true;
    if (!ok && cleaned) this.log.append({ ...this.base(options), status, note: String(new NodeText(cleaned)) });
    return this.shape(status, ok, body, result, cleaned, typeof envelope.code === "string" ? clean(envelope.code, 64) : undefined);
  }

  private shape(status: number, ok: boolean, body: unknown, result: any, message: string, code: string | undefined): NodeResponse {
    const texts = wrapNodeStrings(result);
    return { status, ok, body, result, message: new NodeText(message), plainMessage: message, code: code === undefined ? undefined : new NodeText(code), texts, text: (...path) => textAt(texts, ...path) };
  }

  private keyFor(principal: Principal | undefined): string {
    if (principal === "onchain") {
      if (!this.config.onchainKey) throw new MissingCredential("no on-chain key: run `azoa-sim setup` (or set AZOA_ONCHAIN_KEY_FILE)");
      return this.config.onchainKey;
    }
    return this.config.apiKey;
  }

  private base(options: CallOptions) {
    return {
      runId: options.runId, scenario: options.scenario, step: options.step, method: options.method,
      path: options.path, keyId: options.session ? "session" : options.principal === "onchain" ? this.config.onchainKeyId : this.config.apiKeyId,
      idempotencyKey: options.idempotencyKey, ...(options.reason && { reason: options.reason }),
    };
  }
}
