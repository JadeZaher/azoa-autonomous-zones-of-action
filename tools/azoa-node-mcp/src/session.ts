import { signCanonical } from "../../azoa-node-cli/src/crypto/canonical.js";
import { totp } from "../../azoa-node-cli/src/crypto/totp.js";
import { AzoaCliError } from "../../azoa-node-cli/src/errors.js";
import { AzoaHttpClient, type RawResponse } from "../../azoa-node-cli/src/http/client.js";
import { STEP_UP_HEADER, STEP_UP_HEADER_VALUE } from "../../azoa-node-cli/src/http/types.js";
import { readKeyFileAtPath, readKeyFileMetaAtPath } from "../../azoa-node-cli/src/storage/keyFile.js";
import type { Config } from "./config.js";
import { registerSecret } from "./scrub.js";

/** Writes need a login this recent; the node's own limit is 10 minutes, so refresh early. */
export const RECENT_REFRESH_MS = 8 * 60_000;
const EXPIRY_SKEW_MS = 30_000;
const TOTP_STEP_MS = 30_000;
/** A code generated this close to a window edge could expire in transit, so wait for the next one. */
const WINDOW_EDGE_MS = 2_000;
const AUTH_FAILURE_COOLDOWN_MS = 5 * 60_000;
const OTHER_FAILURE_COOLDOWN_MS = 60_000;
/** Hard cap on login attempts per minute, whatever the node answers. */
export const MAX_LOGINS_PER_MINUTE = 4;

export interface Clock {
  now(): number;
  sleep(ms: number): Promise<void>;
}

export const systemClock: Clock = { now: () => Date.now(), sleep: (ms) => new Promise((resolve) => setTimeout(resolve, ms)) };

/** A node answer or local login failure, with the node's own {code, message} kept verbatim. */
export class NodeError extends Error {
  constructor(
    readonly code: string,
    message: string,
    readonly status: number | null,
  ) {
    super(message);
    this.name = "NodeError";
  }
}

const STATUS_FALLBACK_CODE: Record<number, string> = {
  401: "AUTH_FAILED",
  403: "PERMISSION_DENIED",
  404: "NOT_FOUND",
  409: "CONFLICT",
  423: "ADMIN_LOCKED",
  429: "RATE_LIMITED",
};

interface ChallengeResponse {
  challengeId: string;
  nonce: string;
  expiresAt: string;
  audience: string;
}

interface SessionResponse {
  accessToken: string;
  expiresAt: string;
}

export interface RequestOptions {
  body?: unknown;
  /** True for every write and for GET routes the node maps as "Recent": forces a login from the last few minutes. */
  needsRecent?: boolean;
}

export interface NodeResponse<T = unknown> {
  status: number;
  data: T;
}

/** Lazy, serialised, recency-aware node-admin session; see AGENTS.md §session. */
export class NodeSession {
  /** Count of completed logins; tests assert on it. */
  loginCount = 0;
  private token: string | undefined;
  private expiresAtMs = 0;
  private authTimeMs = 0;
  private inflightLogin: Promise<void> | undefined;
  private lastTotpStep = -1;
  private cooldownUntilMs = 0;
  private cooldownError: NodeError | undefined;
  private readonly loginTimes: number[] = [];
  private readonly client: AzoaHttpClient;

  constructor(
    private readonly config: Config,
    private readonly clock: Clock = systemClock,
  ) {
    this.client = new AzoaHttpClient(config.nodeOrigin, () => this.token);
  }

  /** Whole seconds since the last successful login, or null before the first. */
  sessionAgeSeconds(): number | null {
    return this.token ? Math.floor((this.clock.now() - this.authTimeMs) / 1000) : null;
  }

  /** Authenticated request: lazy login, recency guard for writes, exactly one re-login retry. */
  async request<T = unknown>(method: string, path: string, options: RequestOptions = {}): Promise<NodeResponse<T>> {
    if (this.needsLogin(options.needsRecent === true)) await this.loginShared();
    const usedToken = this.token;
    let response = await this.client.raw(method, path, options.body);
    if (this.isReauthRequired(response)) {
      await this.reloginAfterRejection(usedToken);
      response = await this.client.raw(method, path, options.body);
      if (this.isReauthRequired(response)) throw this.errorFrom(response, method, path);
    }
    return this.interpret<T>(response, method, path);
  }

  /** Unauthenticated GET on the pinned origin (health, registration policy). */
  async publicGet<T = unknown>(path: string): Promise<NodeResponse<T>> {
    const response = await new AzoaHttpClient(this.config.nodeOrigin).raw("GET", path);
    return this.interpret<T>(response, "GET", path);
  }

  // Recency/expiry guard: a write needs a login newer than RECENT_REFRESH_MS (node limit: 10 min).
  private needsLogin(needsRecent: boolean): boolean {
    if (!this.token) return true;
    const now = this.clock.now();
    if (now >= this.expiresAtMs - EXPIRY_SKEW_MS) return true;
    return needsRecent && now - this.authTimeMs > RECENT_REFRESH_MS;
  }

  private isReauthRequired(response: RawResponse): boolean {
    return response.status === 401 || (response.status === 403 && response.headers.get(STEP_UP_HEADER) === STEP_UP_HEADER_VALUE);
  }

  /** Concurrent callers that hit the same rejection share one login; a caller whose token was already replaced skips it. */
  private async reloginAfterRejection(rejectedToken: string | undefined): Promise<void> {
    if (this.inflightLogin) return this.inflightLogin;
    if (this.token !== rejectedToken) return;
    this.token = undefined;
    await this.loginShared();
  }

  // Login serialisation: parallel tool calls await one shared promise instead of racing challenges and TOTP windows.
  private loginShared(): Promise<void> {
    this.inflightLogin ??= this.login().finally(() => {
      this.inflightLogin = undefined;
    });
    return this.inflightLogin;
  }

  private async login(): Promise<void> {
    if (this.cooldownError && this.clock.now() < this.cooldownUntilMs) throw this.cooldownError;
    for (let attempt = 0; attempt < 2; attempt++) {
      this.reserveLoginSlot();
      try {
        await this.loginAttempt();
        this.cooldownError = undefined;
        return;
      } catch (error) {
        const failure = this.asLoginFailure(error);
        // Only a rejected second factor is worth one more try (its window may have been spent elsewhere); never loop.
        if (failure.code === "AUTH_FAILED" && attempt === 0) {
          await this.waitForNextTotpWindow();
          continue;
        }
        throw this.startCooldown(failure);
      }
    }
  }

  // Rate cap: whatever a hostile or broken node answers, at most MAX_LOGINS_PER_MINUTE logins start per minute.
  private reserveLoginSlot(): void {
    const now = this.clock.now();
    while (this.loginTimes.length > 0 && now - this.loginTimes[0]! >= 60_000) this.loginTimes.shift();
    if (this.loginTimes.length >= MAX_LOGINS_PER_MINUTE) {
      throw new NodeError("LOGIN_RATE_LIMITED", "Too many login attempts in the last minute; the server refuses to try again yet.", null);
    }
    this.loginTimes.push(now);
  }

  private asLoginFailure(error: unknown): NodeError {
    if (error instanceof NodeError) return error;
    if (error instanceof AzoaCliError) return new NodeError(error.code ?? "LOGIN_FAILED", error.message, null);
    return new NodeError("LOGIN_FAILED", error instanceof Error ? error.message : "Login failed.", null);
  }

  // Cooldown after ANY login failure: the same error is replayed instead of touching the node again.
  private startCooldown(failure: NodeError): NodeError {
    const authLike = failure.code === "AUTH_FAILED" || failure.code === "ADMIN_LOCKED";
    const duration = authLike ? AUTH_FAILURE_COOLDOWN_MS : OTHER_FAILURE_COOLDOWN_MS;
    this.cooldownError = new NodeError(failure.code, `${failure.message} (login suspended for ${duration / 60_000 >= 1 ? `${duration / 60_000} minutes` : "1 minute"}; not retried until then)`, null);
    this.cooldownUntilMs = this.clock.now() + duration;
    return this.cooldownError;
  }

  private async loginAttempt(): Promise<void> {
    const meta = readKeyFileMetaAtPath(this.config.keyFile);
    if (meta.encrypted && this.config.passphrase === null) {
      throw new AzoaCliError("The admin key is passphrase-protected; set AZOA_KEY_PASSPHRASE.", 2);
    }
    const challengeResponse = await this.client.call<ChallengeResponse>("POST", "/api/node-admin/auth/challenge", {
      purpose: "admin_login",
      fingerprint: meta.fingerprint,
    });
    const challenge = challengeResponse.data;
    if (challenge.audience !== this.config.nodeOrigin) {
      throw new AzoaCliError(
        `Audience mismatch: challenge audience '${challenge.audience}' does not match '${this.config.nodeOrigin}'. Refusing to sign.`,
        3,
        "AUDIENCE_MISMATCH",
      );
    }
    const keyPair = await readKeyFileAtPath(this.config.keyFile, this.config.passphrase);
    // Sign the server's strings byte-for-byte, exactly as the CLI does (§8 H2).
    const signature = signCanonical(keyPair.privateKey, [
      "admin_login",
      challenge.audience,
      challenge.challengeId,
      challenge.nonce,
      challenge.expiresAt,
    ]);
    const code = await this.nextTotpCode();
    const loginStartedAt = this.clock.now();
    const sessionResponse = await this.client.call<SessionResponse>("POST", "/api/node-admin/auth/session", {
      challengeId: challenge.challengeId,
      publicKey: meta.publicKey,
      signature,
      totp: code,
    });
    registerSecret(sessionResponse.data.accessToken);
    this.token = sessionResponse.data.accessToken;
    const expiresAt = Date.parse(sessionResponse.data.expiresAt);
    this.expiresAtMs = Number.isFinite(expiresAt) ? expiresAt : 0; // unparseable expiry counts as already expired
    this.authTimeMs = loginStartedAt;
    this.loginCount += 1;
  }

  /** A TOTP code is single-use per 30 s window: never reuse a window, and skip codes about to expire. */
  private async nextTotpCode(): Promise<string> {
    let now = this.clock.now();
    const nearEdge = TOTP_STEP_MS - (now % TOTP_STEP_MS) < WINDOW_EDGE_MS;
    if (Math.floor(now / TOTP_STEP_MS) <= this.lastTotpStep || nearEdge) {
      await this.waitForNextTotpWindow();
      now = this.clock.now();
    }
    this.lastTotpStep = Math.floor(now / TOTP_STEP_MS);
    const code = totp(this.config.totpSecret, now / 1000);
    return code;
  }

  private async waitForNextTotpWindow(): Promise<void> {
    const now = this.clock.now();
    await this.clock.sleep(TOTP_STEP_MS - (now % TOTP_STEP_MS) + 1_000);
  }

  private errorFrom(response: RawResponse, method: string, path: string): NodeError {
    const payload = response.result as { code?: string; message?: string } | null;
    const stepUp = response.status === 403 && response.headers.get(STEP_UP_HEADER) === STEP_UP_HEADER_VALUE;
    const code = payload?.code ?? (stepUp ? "STEP_UP_REQUIRED" : STATUS_FALLBACK_CODE[response.status] ?? "NODE_ERROR");
    return new NodeError(code, payload?.message || `HTTP ${response.status} calling ${method} ${path}`, response.status);
  }

  private interpret<T>(response: RawResponse, method: string, path: string): NodeResponse<T> {
    if (response.status >= 400) throw this.errorFrom(response, method, path);
    const payload = response.result as unknown;
    // Most routes answer an AZOAResult envelope; the invitation routes answer bare JSON.
    if (payload && typeof payload === "object" && "isError" in payload) {
      const envelope = payload as { isError: boolean; result: T; message?: string; code?: string };
      if (envelope.isError) throw new NodeError(envelope.code ?? "NODE_ERROR", envelope.message ?? "request failed", response.status);
      return { status: response.status, data: envelope.result };
    }
    return { status: response.status, data: payload as T };
  }
}
