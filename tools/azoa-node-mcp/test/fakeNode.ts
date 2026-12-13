import { createServer, type IncomingMessage, type Server, type ServerResponse } from "node:http";
import { randomBytes, randomUUID } from "node:crypto";
import { computeRowHash, GENESIS_PREV_HASH, type AuditRow } from "../../azoa-node-cli/src/audit/chain.js";
import { buildCanonicalMessage } from "../../azoa-node-cli/src/crypto/canonical.js";
import { verifySignature } from "../../azoa-node-cli/src/crypto/keys.js";
import { totp, totpStep } from "../../azoa-node-cli/src/crypto/totp.js";
import { STEP_UP_HEADER, STEP_UP_HEADER_VALUE } from "../../azoa-node-cli/src/http/types.js";
import { systemClock, type Clock } from "../src/session.js";

/** Virtual time shared by the fake node and the server under test; sleep() just advances it. */
export class VirtualClock implements Clock {
  readonly sleeps: number[] = [];
  constructor(public time: number) {}
  now(): number {
    return this.time;
  }
  async sleep(ms: number): Promise<void> {
    this.sleeps.push(ms);
    this.time += ms;
  }
  advance(ms: number): void {
    this.time += ms;
  }
}

/** Wall-clock time, for the smoke test that talks to a separate process. */
export const realClock: Clock = systemClock;

interface FakeSession {
  principal: string;
  authTime: number;
  expiresAt: number;
  revoked: boolean;
}

export interface FakeNodeOptions {
  audience: () => string;
  clock: Clock;
  publicKey: string;
  fingerprint: string;
  totpSecret: Buffer;
  permissions: string[];
  recentWindowMs?: number;
  sessionMs?: number;
}

/** In-process stand-in for the node at the HTTP edge: real Ed25519 verification, real TOTP, session expiry and the Recent rule. */
export class FakeNode {
  readonly server: Server;
  readonly sessions = new Map<string, FakeSession>();
  readonly challenges = new Map<string, { nonce: string; expiresAt: string; used: boolean }>();
  readonly requests: { method: string; path: string; body: unknown }[] = [];
  /** Every second-factor code the node accepted and every token it issued: the tests' list of things that must never leak. */
  readonly acceptedCodes: string[] = [];
  readonly issuedTokens: string[] = [];
  readonly audit: AuditRow[] = [];
  permissions: string[];
  recentWindowMs: number;
  sessionMs: number;
  alwaysStepUp = false;
  /** Every authenticated request answers 401, even with a fresh token. */
  rejectTokens = false;
  custodyDisabled = false;
  lastTotpStep = -1;
  stepUpResponses = 0;
  sessionAttempts = 0;
  readonly sessionAttemptTimes: number[] = [];
  audienceOverride: string | undefined;
  sessionExpiresAtOverride: string | undefined;
  /** When set, every login challenge fails with the next entry (cycled): a hostile node answering differently each time. */
  challengeFailures: { status: number; code: string }[] = [];

  constructor(private readonly options: FakeNodeOptions) {
    this.permissions = options.permissions;
    this.recentWindowMs = options.recentWindowMs ?? 10 * 60_000;
    this.sessionMs = options.sessionMs ?? 15 * 60_000;
    this.server = createServer((request, response) => void this.handle(request, response));
  }

  async listen(): Promise<string> {
    await new Promise<void>((resolve) => this.server.listen(0, "127.0.0.1", resolve));
    const address = this.server.address();
    if (!address || typeof address === "string") throw new Error("bind failed");
    return `http://127.0.0.1:${address.port}`;
  }

  async close(): Promise<void> {
    await new Promise<void>((resolve) => this.server.close(() => resolve()));
  }

  count(method: string, path: string): number {
    return this.requests.filter((request) => request.method === method && request.path === path).length;
  }

  addAuditRow(actor: string, action: string, target: string): void {
    const prevHash = this.audit.at(-1)?.hash ?? GENESIS_PREV_HASH;
    const row = { seq: this.audit.length + 1, at: new Date(this.options.clock.now()).toISOString(), actor, action, target, outcome: "ok", detail: "", prevHash };
    this.audit.push({ ...row, hash: computeRowHash(row) });
  }

  private send(response: ServerResponse, status: number, body: unknown, headers: Record<string, string> = {}): void {
    response.writeHead(status, { "content-type": "application/json", ...headers });
    response.end(body === undefined ? "" : JSON.stringify(body));
  }

  private ok(response: ServerResponse, result: unknown, status = 200): void {
    this.send(response, status, { result, isError: false, message: "" });
  }

  private fail(response: ServerResponse, status: number, code: string, message: string): void {
    this.send(response, status, { result: null, isError: true, code, message });
  }

  private async handle(request: IncomingMessage, response: ServerResponse): Promise<void> {
    const url = new URL(request.url ?? "/", "http://fake");
    const chunks: Buffer[] = [];
    for await (const chunk of request) chunks.push(chunk as Buffer);
    const raw = Buffer.concat(chunks).toString("utf8");
    const body = raw ? JSON.parse(raw) : undefined;
    const method = request.method ?? "GET";
    this.requests.push({ method, path: url.pathname, body });

    if (method === "GET" && url.pathname === "/health") return this.send(response, 200, { status: "Healthy" });
    if (method === "GET" && url.pathname === "/api/registration/policy") return this.ok(response, { mode: "InviteOnly" });
    if (method === "POST" && url.pathname === "/api/node-admin/auth/challenge") return this.challenge(response);
    if (method === "POST" && url.pathname === "/api/node-admin/auth/session") return this.login(body, response);

    const header = request.headers.authorization;
    const session = header?.startsWith("Bearer ") ? this.sessions.get(header.slice(7)) : undefined;
    if (this.rejectTokens || !session || session.revoked || this.options.clock.now() >= session.expiresAt) return this.send(response, 401, undefined);
    return this.route(method, url, body, session, response);
  }

  private challengeCount = 0;

  private challenge(response: ServerResponse): void {
    if (this.challengeFailures.length > 0) {
      const failure = this.challengeFailures[this.challengeCount++ % this.challengeFailures.length]!;
      return this.fail(response, failure.status, failure.code, "no");
    }
    const challengeId = randomUUID();
    const nonce = randomBytes(16).toString("base64url");
    const expiresAt = new Date(this.options.clock.now() + 60_000).toISOString();
    this.challenges.set(challengeId, { nonce, expiresAt, used: false });
    this.ok(response, { challengeId, nonce, expiresAt, audience: this.audienceOverride ?? this.options.audience() });
  }

  private login(body: Record<string, string>, response: ServerResponse): void {
    this.sessionAttempts += 1;
    this.sessionAttemptTimes.push(this.options.clock.now());
    const challenge = this.challenges.get(body.challengeId ?? "");
    if (!challenge || challenge.used || body.publicKey !== this.options.publicKey) return this.fail(response, 401, "AUTH_FAILED", "Authentication failed.");
    challenge.used = true;
    const message = buildCanonicalMessage(["admin_login", this.options.audience(), body.challengeId!, challenge.nonce, challenge.expiresAt]);
    if (!verifySignature(this.options.publicKey, message, body.signature ?? "")) return this.fail(response, 401, "AUTH_FAILED", "Authentication failed.");
    const now = this.options.clock.now();
    const step = totpStep(now / 1000);
    // A code is valid for its own window only, and only once.
    if (body.totp !== totp(this.options.totpSecret, now / 1000) || step <= this.lastTotpStep) return this.fail(response, 401, "AUTH_FAILED", "Authentication failed.");
    this.lastTotpStep = step;
    this.acceptedCodes.push(body.totp);
    const accessToken = `tok.${randomBytes(24).toString("base64url")}`;
    this.issuedTokens.push(accessToken);
    this.sessions.set(accessToken, { principal: "admin:ai-operator-id", authTime: now, expiresAt: now + this.sessionMs, revoked: false });
    this.ok(response, {
      accessToken,
      expiresAt: this.sessionExpiresAtOverride ?? new Date(now + this.sessionMs).toISOString(),
      handle: `h-${randomUUID()}`,
      principal: "admin:ai-operator-id",
      permissions: this.permissions,
      admin: { id: "ai-operator-id", username: "ai-operator", roles: ["operations", "custody-operator"] },
    });
  }

  private route(method: string, url: URL, body: unknown, session: FakeSession, response: ServerResponse): void {
    const path = url.pathname;
    const isWrite = method !== "GET";
    const recent = this.options.clock.now() - session.authTime <= this.recentWindowMs;
    if (isWrite && (this.alwaysStepUp || !recent)) {
      this.stepUpResponses += 1;
      return this.send(response, 403, { result: null, isError: true, code: "STEP_UP_REQUIRED", message: "Recent login required." }, { [STEP_UP_HEADER]: STEP_UP_HEADER_VALUE });
    }
    const need = (permission: string): boolean => {
      if (this.permissions.includes(permission)) return true;
      this.fail(response, 403, "PERMISSION_DENIED", `Missing ${permission}.`);
      return false;
    };

    if (method === "GET" && path === "/api/node-admin/me") {
      return this.ok(response, {
        principal: session.principal,
        admin: { id: "ai-operator-id", username: "ai-operator", status: "active", roles: ["operations", "custody-operator"] },
        permissions: this.permissions,
        session: { handle: "opaque-handle", authTime: new Date(session.authTime).toISOString(), expiresAt: new Date(session.expiresAt).toISOString() },
      });
    }
    if (method === "GET" && path === "/api/operator/custody/status") return need("custody.wallets.read") ? this.ok(response, { mode: this.custodyDisabled ? "Disabled" : "Local" }) : undefined;
    if (method === "GET" && path === "/api/operator/custody/wallets") return need("custody.wallets.read") ? this.ok(response, { items: [] }) : undefined;
    if (method === "POST" && path === "/api/operator/custody/wallets") {
      if (!need("custody.wallets.create")) return;
      if (this.custodyDisabled) return this.fail(response, 409, "CUSTODY_DISABLED", "Custody is not available on this node.");
      this.addAuditRow("admin:ai-operator-id", "custody.wallet.create", "wallet");
      return this.ok(response, { id: randomUUID(), ...(body as object) }, 201);
    }
    if (method === "GET" && path === "/api/operator/invitations") return need("invites.manage") ? this.send(response, 200, { items: [] }) : undefined;
    if (method === "POST" && path === "/api/operator/invitations") {
      if (!need("invites.manage")) return;
      const requested = body as { kind: string; verified?: boolean; nodeAdminRole?: string };
      return this.send(response, 200, {
        id: randomUUID(), kind: requested.kind, status: "pending", verified: requested.verified ?? false, nodeAdminRole: requested.nodeAdminRole ?? null,
        expiresAt: "2027-02-01T00:00:00Z", createdBy: "admin:ai-operator-id", token: "raw-token-extra-field", inviteUrl: "https://app.example/invite#one-time-token-value",
      });
    }
    if (method === "GET" && path.startsWith("/api/admin/fiat-payouts")) return need("money.read") ? this.ok(response, { id: path.split("/").pop(), status: "Parked" }) : undefined;
    if (method === "POST" && /^\/api\/admin\/fiat-payouts\/[^/]+\/(return|advance)$/.test(path)) return need("money.operate") ? this.ok(response, { status: "Returned" }) : undefined;
    if (method === "GET" && /^\/api\/admin\/platform-token\/creation\/[0-9a-f]{32,64}$/.test(path)) {
      return need("money.read") ? this.ok(response, { operationId: path.split("/").pop(), version: 5, state: "AwaitingConsent", chainType: "Algorand", network: "Mainnet", walletAddress: "RESERVE", secretInternal: "x" }) : undefined;
    }
    if (method === "GET" && /^\/api\/admin\/platform-token\/creation\/[0-9a-f]{32,64}\/preview$/.test(path)) {
      return need("money.read") ? this.ok(response, { wouldSucceed: true, networkFeeBaseUnits: "1000", reservedBalanceBaseUnits: "100000", nativeCurrency: "ALGO",
        nativeDecimals: 6, validFromPosition: "100", validUntilPosition: "1100", asset: { name: "Arda", unitName: "ARDA", totalBaseUnits: "1000000000000000", decimals: 2 }, secretInternal: "x" }) : undefined;
    }
    if (method === "POST" && /^\/api\/admin\/platform-token\/creation\/[0-9a-f]{32,64}\/(authorize-and-accept|continue|confirm)$/.test(path)) {
      if (!need("platform.genesis")) return;
      const state = path.endsWith("confirm") ? "Completed" : path.endsWith("continue") ? "Submitted" : "Admitted";
      return this.ok(response, { operationId: path.split("/")[5], version: 7, state, chainType: "Algorand", network: "Mainnet", walletAddress: "RESERVE" }, state === "Completed" ? 200 : 202);
    }
    if (method === "POST" && path === "/api/admin/platform-token/partitions") {
      if (!need("platform.genesis")) return;
      const budget = (body as { partitions: Record<string, string> }).partitions["on-ramp"];
      return this.ok(response, { assetId: "777", unitName: "ARDA", decimals: 2, totalSupply: "1000000000000000", version: 4, partitions: [{ name: "on-ramp", declared: budget }], reserveAddress: "SECRET" });
    }
    if (method === "POST" && path === "/api/operator/fiat/price-schedule") {
      if (!need("governance.write")) return;
      const price = body as { chainType: string; assetId: string; unitsPerMinorUnit: string; source: string };
      return this.ok(response, { ...price, currencyCode: "USD", version: 3, status: "Active", declaredAt: "2026-12-13T00:00:00Z", registeredAt: "2026-12-13T00:00:01Z", registeredByUserId: "secret-user" });
    }
    if (method === "GET" && path === "/api/node-admin/audit") {
      const afterSeq = Number(url.searchParams.get("afterSeq") ?? 0);
      const limit = Number(url.searchParams.get("limit") ?? 100);
      const head = this.audit.at(-1);
      return this.ok(response, { rows: this.audit.filter((row) => row.seq > afterSeq).slice(0, limit), head: { seq: head?.seq ?? 0, hash: head?.hash ?? GENESIS_PREV_HASH } });
    }
    if (method === "GET" && path === "/api/node-admin/audit/verify") {
      const head = this.audit.at(-1);
      return this.ok(response, { ok: true, fromSeq: 0, verifiedThroughSeq: head?.seq ?? 0, headHash: head?.hash ?? GENESIS_PREV_HASH });
    }
    return this.fail(response, 404, "NOT_FOUND", "No such route.");
  }
}
