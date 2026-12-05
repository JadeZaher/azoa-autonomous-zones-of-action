import { createHash } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";

export interface SimConfig {
  nodeUrl: string;
  /** Scheme + host + port of the node; every request is pinned to it. */
  nodeOrigin: string;
  /** Short id of node origin + key id: namespaces the ledger so switching nodes never reuses another node's ids. */
  namespace: string;
  apiKey: string;
  apiKeyId: string;
  tenantUserId: string | undefined;
  logPath: string;
  statePath: string;
  maxEventsPerRun: number;
  maxEventsPerHour: number;
  maxEventsPerDay: number;
  maxAmount: bigint;
  maxAmountPerHour: bigint;
  maxAmountPerDay: bigint;
  paceMs: number;
  /** The operator asserts the node's fiat environment is test (the node itself does not state it). */
  assumeFiatTest: boolean;
  /** Delay between writes on the Simulated rail (its limit is 30 mints a minute per account). */
  simPaceMs: number;
  partition: string;
  reserveAddress: string | undefined;
  assetId: string | undefined;
  /** Second credential: a self-issued key carrying signing scopes (see `azoa-sim setup`). */
  onchainKey: string | undefined;
  onchainKeyId: string;
  onchainKeyFile: string;
  /** Login file of the tenant user, used only by `setup` to open a first-party session. */
  loginFile: string | undefined;
}

export type Principal = "tenant" | "onchain";

/** Every secret value the process may hold; fed to the scrubber. */
export const secretsOf = (config: SimConfig, extra: readonly string[] = []): string[] =>
  [config.apiKey, ...(config.onchainKey ? [config.onchainKey] : []), ...extra];

export class ConfigError extends Error {}

const LOOPBACK = new Set(["127.0.0.1", "localhost", "[::1]", "::1"]);

const count = (raw: string | undefined, fallback: number, name: string): number => {
  if (raw === undefined || raw === "") return fallback;
  const value = Number(raw);
  if (!Number.isInteger(value) || value < 0) throw new ConfigError(`${name} must be a non-negative integer`);
  return value;
};

const amount = (raw: string | undefined, fallback: bigint, name: string): bigint => {
  if (raw === undefined || raw === "") return fallback;
  try {
    const value = BigInt(raw);
    if (value <= 0n) throw new Error("not positive");
    return value;
  } catch {
    throw new ConfigError(`${name} must be a positive integer (base units)`);
  }
};

/** https only; http is accepted for loopback with an explicit AZOA_ALLOW_INSECURE=1. */
function parseNode(raw: string, allowInsecure: boolean): { url: string; origin: string } {
  let parsed: URL;
  try { parsed = new URL(raw.trim()); } catch { throw new ConfigError("AZOA_NODE_URL must be an absolute URL"); }
  if (parsed.username || parsed.password) throw new ConfigError("AZOA_NODE_URL must not contain credentials");
  if (parsed.pathname !== "/" || parsed.search || parsed.hash) throw new ConfigError("AZOA_NODE_URL must be a bare origin (no path or query)");
  const insecureOk = parsed.protocol === "http:" && LOOPBACK.has(parsed.hostname) && allowInsecure;
  if (parsed.protocol !== "https:" && !insecureOk) throw new ConfigError("AZOA_NODE_URL must be https (http only for loopback with AZOA_ALLOW_INSECURE=1)");
  return { url: parsed.origin, origin: parsed.origin };
}

/** Env-only configuration; the key comes from a file or a variable and is never echoed. */
export function loadConfig(env: NodeJS.ProcessEnv = process.env): SimConfig {
  const node = parseNode(env.AZOA_NODE_URL ?? "", env.AZOA_ALLOW_INSECURE === "1");
  let apiKey = (env.AZOA_TENANT_API_KEY ?? "").trim();
  if (!apiKey && env.AZOA_TENANT_API_KEY_FILE) {
    try {
      apiKey = readFileSync(env.AZOA_TENANT_API_KEY_FILE, "utf8").trim();
    } catch {
      throw new ConfigError("AZOA_TENANT_API_KEY_FILE could not be read");
    }
  }
  if (!apiKey) throw new ConfigError("Set AZOA_TENANT_API_KEY_FILE (or AZOA_TENANT_API_KEY)");
  const tenantKeyFile = env.AZOA_TENANT_API_KEY_FILE;
  const onchainKeyFile = env.AZOA_ONCHAIN_KEY_FILE || (tenantKeyFile ? join(dirname(tenantKeyFile), "zz-sim-onchain.apikey") : resolve(".sim/zz-sim-onchain.apikey"));
  let onchainKey = (env.AZOA_ONCHAIN_API_KEY ?? "").trim();
  if (!onchainKey && existsSync(onchainKeyFile)) onchainKey = readFileSync(onchainKeyFile, "utf8").trim();
  const apiKeyId = env.AZOA_TENANT_API_KEY_ID?.trim() || "unspecified";
  const identity = apiKeyId !== "unspecified" ? apiKeyId : createHash("sha256").update(apiKey).digest("hex").slice(0, 8);
  const namespace = createHash("sha256").update(`${node.origin}|${identity}`).digest("hex").slice(0, 12);
  const logPath = resolve(env.AZOA_SIM_LOG || ".sim/events.jsonl");
  return {
    nodeUrl: node.url,
    nodeOrigin: node.origin,
    namespace,
    apiKey,
    apiKeyId,
    tenantUserId: env.AZOA_TENANT_USER_ID?.trim() || undefined,
    logPath,
    statePath: env.AZOA_SIM_STATE ? resolve(env.AZOA_SIM_STATE) : join(dirname(logPath), `state-${namespace}.json`),
    maxEventsPerRun: count(env.AZOA_SIM_MAX_EVENTS_PER_RUN, 25, "AZOA_SIM_MAX_EVENTS_PER_RUN"),
    maxEventsPerHour: count(env.AZOA_SIM_MAX_EVENTS_PER_HOUR, 100, "AZOA_SIM_MAX_EVENTS_PER_HOUR"),
    maxEventsPerDay: count(env.AZOA_SIM_MAX_EVENTS_PER_DAY, 500, "AZOA_SIM_MAX_EVENTS_PER_DAY"),
    maxAmount: amount(env.AZOA_SIM_MAX_AMOUNT, 1000n, "AZOA_SIM_MAX_AMOUNT"),
    maxAmountPerHour: amount(env.AZOA_SIM_MAX_AMOUNT_PER_HOUR, 5000n, "AZOA_SIM_MAX_AMOUNT_PER_HOUR"),
    maxAmountPerDay: amount(env.AZOA_SIM_MAX_AMOUNT_PER_DAY, 20000n, "AZOA_SIM_MAX_AMOUNT_PER_DAY"),
    assumeFiatTest: env.AZOA_SIM_ASSUME_FIAT_TEST === "1",
    paceMs: count(env.AZOA_SIM_PACE_MS, 250, "AZOA_SIM_PACE_MS"),
    simPaceMs: count(env.AZOA_SIM_SIMULATED_PACE_MS, 2200, "AZOA_SIM_SIMULATED_PACE_MS"),
    partition: env.AZOA_SIM_PARTITION || "contributor",
    reserveAddress: env.AZOA_SIM_RESERVE_ADDRESS?.trim() || undefined,
    assetId: env.AZOA_SIM_ASSET_ID?.trim() || undefined,
    onchainKey: onchainKey || undefined,
    onchainKeyId: env.AZOA_ONCHAIN_KEY_ID?.trim() || (existsSync(`${onchainKeyFile}.id`) ? readFileSync(`${onchainKeyFile}.id`, "utf8").trim() : "unspecified"),
    onchainKeyFile,
    loginFile: env.AZOA_TENANT_LOGIN_FILE?.trim() || undefined,
  };
}
