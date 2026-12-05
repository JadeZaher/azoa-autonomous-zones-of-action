import { execFileSync } from "node:child_process";
import { chmodSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname } from "node:path";
import { secretsOf, type SimConfig } from "./config.ts";
import { NodeClient, type FetchLike } from "./http.ts";
import { EventLog } from "./log.ts";
import { scrub } from "./redact.ts";
import { untrusted } from "./untrusted.ts";

export const ONCHAIN_KEY_NAME = "zz-sim-onchain";
/** Scopes the on-chain scenarios need; every one is in AzoaScopes.SelfIssuableScopes. */
export const ONCHAIN_SCOPES = ["token:create:sign", "units:issue", "nft:mint"] as const;

export interface SetupResult { ok: boolean; steps: string[]; keyId?: string; operatorNeeded?: string }

const keyIdFile = (config: SimConfig) => `${config.onchainKeyFile}.id`;

/** Restricts the file to the current user (Windows icacls; chmod 600 elsewhere). */
export function lockDown(path: string): void {
  if (process.platform === "win32") {
    const user = process.env.USERNAME ?? "";
    execFileSync("icacls", [path, "/inheritance:r", "/grant:r", `${user}:F`], { stdio: "ignore" });
  } else chmodSync(path, 0o600);
}

/**
 * Idempotent self-serve provisioning. Signs in as the tenant user (first-party session, held only in memory),
 * then mints a key with the signing scopes the user may self-issue (POST /api/apikey; needs the dapp developer role).
 * Nothing secret is printed or logged; the key lands in a locked-down file.
 */
export async function runSetup(config: SimConfig, fetchImpl?: FetchLike): Promise<SetupResult> {
  const steps: string[] = [];
  if (config.onchainKey) {
    steps.push(`on-chain key already present at ${config.onchainKeyFile}; nothing to do (delete the file to re-provision)`);
    return { ok: true, steps };
  }
  if (!config.loginFile) return { ok: false, steps: ["AZOA_TENANT_LOGIN_FILE is not set: setup signs in as the tenant user to issue the key"] };

  const login = JSON.parse(readFileSync(config.loginFile, "utf8")) as { email?: string; password?: string; userId?: string };
  if (!login.email || !login.password) return { ok: false, steps: ["login file needs email and password"] };
  const log = new EventLog(config.logPath, secretsOf(config, [login.password]));
  const client = new NodeClient(config, log, fetchImpl);
  const call = (step: string, method: "GET" | "POST", path: string, session?: string, body?: unknown) =>
    client.call({ method, path, body, runId: "setup", scenario: "setup", step, write: method === "POST", ...(session && { session }), anonymous: !session });

  const signedIn = await call("login", "POST", "/api/user/login", undefined, { email: login.email, password: login.password });
  const session = typeof signedIn.result === "string" ? signedIn.result : undefined;
  if (!signedIn.ok || !session) return { ok: false, steps: [`login failed (HTTP ${signedIn.status}): ${untrusted(scrub(signedIn.message, [login.password]))}`] };
  steps.push("signed in as the tenant user (first-party session, memory only)");
  const secrets = secretsOf(config, [session, login.password]);

  const issuable = await call("scopes", "GET", "/api/apikey/scopes", session);
  const names: string[] = Array.isArray(issuable.result) ? issuable.result.map((s: any) => s.scope) : [];
  const missing = ONCHAIN_SCOPES.filter((scope) => !names.includes(scope));
  if (!issuable.ok || missing.length > 0) {
    if (names.length === 0) {
      // Developer access is the gate: file the member's one request (idempotent server-side) and hand the decision to an operator.
      const status = await call("developer-access", "GET", "/api/developer-access", session);
      const requested = await call("developer-access-request", "POST", "/api/developer-access/requests", session, { purpose: "zz-sim test driver: self-issue signing scopes for simulated testnet events" });
      steps.push(`developer access is not granted; request filed (HTTP ${requested.status}) ${untrusted(requested.message || status.message)}`);
      const who = login.userId ?? config.tenantUserId ?? "<tenant user id>";
      return {
        ok: false, steps,
        operatorNeeded: `Approve developer access for the tenant user (permission: a recent node-operator session, NodeOperatorSession + RecentNodeOperatorSession): POST /api/operator/developer-access/${who}/decision with {"approve":true}, e.g. .\\azoa-ai-operator.ps1 POST /api/operator/developer-access/${who}/decision '{"approve":true}' (or the owner profile), then re-run azoa-sim setup.`,
      };
    }
    return { ok: false, steps: [...steps, `not self-issuable: ${missing.join(", ")}`] };
  }
  steps.push(`issuable scopes confirmed: ${ONCHAIN_SCOPES.join(", ")}`);

  const existing = await call("list", "GET", "/api/apikey", session);
  const active = (Array.isArray(existing.result) ? existing.result : []).find((k: any) => k.name === ONCHAIN_KEY_NAME && k.isActive && !k.revokedAt);
  // A named key exists but its raw value is gone: rotate OUR key (never the tenant key) to get a successor.
  const issued = active
    ? await call("rotate", "POST", `/api/apikey/${active.id}/rotate`, session)
    : await call("create", "POST", "/api/apikey", session, { name: ONCHAIN_KEY_NAME, scopes: ONCHAIN_SCOPES.join(","), expiresInDays: 30 });
  const raw: unknown = issued.result?.key;
  if (!issued.ok || typeof raw !== "string") return { ok: false, steps: [...steps, `key issuance failed (HTTP ${issued.status}): ${untrusted(scrub(issued.message, secrets))}`] };

  mkdirSync(dirname(config.onchainKeyFile), { recursive: true });
  writeFileSync(config.onchainKeyFile, raw, { mode: 0o600 });
  lockDown(config.onchainKeyFile);
  writeFileSync(keyIdFile(config), String(issued.result.id));
  steps.push(`${active ? "rotated" : "created"} key ${issued.result.id} (scopes ${issued.result.scopes}); stored in ${config.onchainKeyFile} with owner-only permissions`);
  return { ok: true, steps, keyId: String(issued.result.id) };
}

