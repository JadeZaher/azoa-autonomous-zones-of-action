import { readFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";

export interface SimConfig {
  nodeUrl: string;
  apiKey: string;
  apiKeyId: string;
  tenantUserId: string | undefined;
  logPath: string;
  statePath: string;
  maxEventsPerRun: number;
  maxAmount: bigint;
  paceMs: number;
  partition: string;
  reserveAddress: string | undefined;
  assetId: string | undefined;
}

export class ConfigError extends Error {}

const positiveInteger = (raw: string | undefined, fallback: number, name: string): number => {
  if (raw === undefined || raw === "") return fallback;
  const value = Number(raw);
  if (!Number.isInteger(value) || value < 0) throw new ConfigError(`${name} must be a non-negative integer`);
  return value;
};

/** Env-only configuration; the key comes from a file or a variable and is never echoed. */
export function loadConfig(env: NodeJS.ProcessEnv = process.env): SimConfig {
  const nodeUrl = (env.AZOA_NODE_URL ?? "").trim().replace(/\/+$/, "");
  if (!/^https?:\/\//.test(nodeUrl)) throw new ConfigError("AZOA_NODE_URL is required (http/https URL)");
  let apiKey = (env.AZOA_TENANT_API_KEY ?? "").trim();
  if (!apiKey && env.AZOA_TENANT_API_KEY_FILE) {
    try {
      apiKey = readFileSync(env.AZOA_TENANT_API_KEY_FILE, "utf8").trim();
    } catch {
      throw new ConfigError("AZOA_TENANT_API_KEY_FILE could not be read");
    }
  }
  if (!apiKey) throw new ConfigError("Set AZOA_TENANT_API_KEY_FILE (or AZOA_TENANT_API_KEY)");
  const logPath = resolve(env.AZOA_SIM_LOG || ".sim/events.jsonl");
  const maxAmount = BigInt(env.AZOA_SIM_MAX_AMOUNT || "1000");
  if (maxAmount <= 0n) throw new ConfigError("AZOA_SIM_MAX_AMOUNT must be positive");
  return {
    nodeUrl,
    apiKey,
    apiKeyId: env.AZOA_TENANT_API_KEY_ID?.trim() || "unspecified",
    tenantUserId: env.AZOA_TENANT_USER_ID?.trim() || undefined,
    logPath,
    statePath: env.AZOA_SIM_STATE ? resolve(env.AZOA_SIM_STATE) : join(dirname(logPath), "state.json"),
    maxEventsPerRun: positiveInteger(env.AZOA_SIM_MAX_EVENTS_PER_RUN, 25, "AZOA_SIM_MAX_EVENTS_PER_RUN"),
    maxAmount,
    paceMs: positiveInteger(env.AZOA_SIM_PACE_MS, 250, "AZOA_SIM_PACE_MS"),
    partition: env.AZOA_SIM_PARTITION || "contributor",
    reserveAddress: env.AZOA_SIM_RESERVE_ADDRESS?.trim() || undefined,
    assetId: env.AZOA_SIM_ASSET_ID?.trim() || undefined,
  };
}
