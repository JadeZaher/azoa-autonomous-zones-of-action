import { execFileSync } from "node:child_process";
import { chmodSync, existsSync, mkdirSync, readFileSync, unlinkSync, writeFileSync } from "node:fs";
import { dirname } from "node:path";
import { secretsOf, type SimConfig } from "./config.ts";
import { expectId, seg } from "./ids.ts";
import { NodeClient, type FetchLike } from "./http.ts";
import { Ledger } from "./ledger.ts";
import { EventLog } from "./log.ts";
import { say } from "./nodetext.ts";
import { scrub } from "./redact.ts";
import { clean } from "./untrusted.ts";

export const ONCHAIN_KEY_NAME = "zz-sim-onchain";
/** Scopes the on-chain scenarios need; every one is in AzoaScopes.SelfIssuableScopes. The issued key must carry EXACTLY these. */
export const ONCHAIN_SCOPES = ["token:create:sign", "units:issue", "nft:mint"] as const;

export interface SetupOptions { reason: string; rotate?: boolean; confirm?: boolean }
export interface SetupResult { ok: boolean; steps: string[]; keyId?: string; operatorNeeded?: string }

/** Restricts the file to the current user (Windows icacls; chmod 600 elsewhere). Throws if it cannot. */
export function lockDown(path: string): void {
  if (process.platform === "win32") {
    const user = process.env.USERNAME ?? "";
    execFileSync("icacls", [path, "/inheritance:r", "/grant:r", `${user}:F`], { stdio: "ignore" });
  } else chmodSync(path, 0o600);
}

/** Creates an empty file, locks it down (fail closed: the file is deleted if locking fails), and only then writes the secret. */
export function writeSecretFile(path: string, contents: string, lock: (path: string) => void = lockDown): void {
  mkdirSync(dirname(path), { recursive: true });
  writeFileSync(path, "", { mode: 0o600 });
  try {
    lock(path);
  } catch {
    try { unlinkSync(path); } catch { /* nothing more to do */ }
    throw new Error("could not restrict the key file to the current user; nothing was written");
  }
  writeFileSync(path, contents);
}

const sameScopes = (scopes: unknown): boolean => {
  const list = String(scopes ?? "").split(",").map((s) => s.trim()).filter(Boolean).sort();
  return list.length === ONCHAIN_SCOPES.length && [...ONCHAIN_SCOPES].sort().every((scope, index) => scope === list[index]);
};

/**
 * Idempotent self-serve provisioning. Signs in as the tenant user (first-party session, memory only), then mints a key with
 * exactly the signing scopes the user may self-issue (POST /api/apikey; needs developer access). It returns early when the
 * key file exists and the node confirms that key is active; it rotates only with rotate + confirm + a reason. Issuing counts
 * against the rolling event cap. The key lands in an owner-only file and is never printed.
 */
export async function runSetup(config: SimConfig, options: SetupOptions, fetchImpl?: FetchLike): Promise<SetupResult> {
  const steps: string[] = [];
  const reason = clean(options.reason ?? "", 200);
  if (!reason) return { ok: false, steps: ["setup needs a non-empty reason (logged)"] };
  if (!config.loginFile) return { ok: false, steps: ["AZOA_TENANT_LOGIN_FILE is not set: setup signs in as the tenant user to issue the key"] };

  let login: { email?: string; password?: string; userId?: string };
  try {
    login = JSON.parse(readFileSync(config.loginFile, "utf8"));
  } catch {
    return { ok: false, steps: ["the login file could not be read as JSON"] };
  }
  if (!login.email || !login.password) return { ok: false, steps: ["login file needs email and password"] };
  const secrets = secretsOf(config, [login.password]);
  const log = new EventLog(config.logPath, secrets, config.nodeOrigin);
  const client = new NodeClient(config, log, fetchImpl);
  log.append({ runId: "setup", scenario: "setup", step: "setup-start", method: "-", path: "-", status: "ledger", keyId: config.apiKeyId, reason, note: `rotate=${options.rotate === true}` });
  const call = (step: string, method: "GET" | "POST", path: string, session?: string, body?: unknown) =>
    client.call({ method, path, body, runId: "setup", scenario: "setup", step, write: method === "POST", reason, ...(session && { session }), anonymous: !session });

  const signedIn = await call("login", "POST", "/api/user/login", undefined, { email: login.email, password: login.password });
  const session = typeof signedIn.result === "string" ? signedIn.result : undefined;
  if (!signedIn.ok || !session) return { ok: false, steps: [`login failed (HTTP ${signedIn.status}) ${scrub(String(signedIn.message), [login.password])}`] };
  steps.push("signed in as the tenant user (first-party session, memory only)");
  const withSession = [...secrets, session];

  const issuable = await call("scopes", "GET", "/api/apikey/scopes", session);
  const names: string[] = Array.isArray(issuable.result) ? issuable.result.map((s: any) => s.scope) : [];
  const missing = ONCHAIN_SCOPES.filter((scope) => !names.includes(scope));
  const keyOnDisk = existsSync(config.onchainKeyFile) ? readFileSync(config.onchainKeyFile, "utf8").trim() : "";
  const sidecar = existsSync(`${config.onchainKeyFile}.id`) ? readFileSync(`${config.onchainKeyFile}.id`, "utf8").trim() : "";

  const listed = await call("list", "GET", "/api/apikey", session);
  const mine = (Array.isArray(listed.result) ? listed.result : []).filter((k: any) => k.name === ONCHAIN_KEY_NAME && k.isActive && !k.revokedAt);
  const active = mine.find((k: any) => k.id === sidecar) ?? mine[0];
  if (keyOnDisk && active && active.id === sidecar && sameScopes(active.scopes) && !(options.rotate && options.confirm)) {
    steps.push(`on-chain key already provisioned and confirmed active by the node (id ${expectId("guid", active.id, "key")}); nothing to do`);
    return { ok: true, steps, keyId: active.id };
  }

  if (!issuable.ok || missing.length > 0) {
    if (names.length === 0) {
      const status = await call("developer-access", "GET", "/api/developer-access", session);
      const requested = await call("developer-access-request", "POST", "/api/developer-access/requests", session, { purpose: "zz-sim test driver: self-issue signing scopes for simulated testnet events" });
      steps.push(`developer access is not granted; request filed (HTTP ${requested.status}) ${requested.message}${status.status === 200 ? "" : ""}`);
      const who = login.userId ?? config.tenantUserId ?? "<tenant user id>";
      return {
        ok: false, steps,
        operatorNeeded: `Approve developer access for the tenant user (permission: a recent node-operator session, NodeOperatorSession + RecentNodeOperatorSession): POST /api/operator/developer-access/${who}/decision with {"approve":true}, e.g. .\\azoa-ai-operator.ps1 POST /api/operator/developer-access/${who}/decision '{"approve":true}' (or the owner profile), then re-run azoa-sim setup.`,
      };
    }
    return { ok: false, steps: [...steps, `not self-issuable: ${missing.join(", ")}`] };
  }

  const rotating = Boolean(active) && options.rotate === true && options.confirm === true;
  if (active && !rotating) {
    return { ok: false, steps: [...steps, `an active ${ONCHAIN_KEY_NAME} key exists but its value is ${keyOnDisk ? "not confirmed by this key id" : "not on disk"}; re-run with rotate and confirm (and a reason) to replace it`] };
  }

  // Issuing is an event like any other: it counts against the rolling caps.
  const ledger = new Ledger(config.statePath, config.namespace);
  const refusal = ledger.tryReserve("setup", 0n, { perHour: config.maxEventsPerHour, perDay: config.maxEventsPerDay, amountPerHour: config.maxAmountPerHour, amountPerDay: config.maxAmountPerDay });
  if (refusal) return { ok: false, steps: [...steps, `${refusal}; setup not performed`] };

  const issued = rotating
    ? await call("rotate", "POST", `/api/apikey/${seg(expectId("guid", active.id, "key"))}/rotate`, session)
    : await call("create", "POST", "/api/apikey", session, { name: ONCHAIN_KEY_NAME, scopes: ONCHAIN_SCOPES.join(","), expiresInDays: 30 });
  const raw: unknown = issued.result?.key;
  if (!issued.ok || typeof raw !== "string") return { ok: false, steps: [...steps, `key issuance failed (HTTP ${issued.status}) ${scrub(String(issued.message), withSession)}`] };
  const newId = expectId("guid", issued.result.id, "key");
  if (!sameScopes(issued.result.scopes)) {
    // Anything other than exactly the intended scopes is revoked, never stored.
    const revoked = await call("revoke", "POST", `/api/apikey/${seg(newId)}/revoke`, session);
    const outcome = revoked.ok ? "it was revoked and not stored" : `REVOKING IT FAILED (HTTP ${revoked.status}): an unexpected key may still be active, id ${newId}; revoke it by hand`;
    return { ok: false, steps: [...steps, `the issued key carried unexpected scopes (${say`${issued.text("scopes")}`}); ${outcome}`] };
  }

  writeSecretFile(config.onchainKeyFile, raw);
  writeFileSync(`${config.onchainKeyFile}.id`, newId);
  steps.push(`${rotating ? "rotated" : "created"} key ${newId} with exactly ${ONCHAIN_SCOPES.join(", ")}; stored in ${config.onchainKeyFile} with owner-only permissions`);
  return { ok: true, steps, keyId: newId };
}
