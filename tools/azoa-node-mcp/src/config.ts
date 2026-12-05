import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { base32Decode } from "../../azoa-node-cli/src/crypto/totp.js";
import { checkCredentialFile } from "./credentialFiles.js";
import { registerSecret } from "./scrub.js";

export interface Config {
  /** Pinned node origin (the audience every login challenge must match). */
  nodeOrigin: string;
  keyFile: string;
  passphrase: string | null;
  totpSecret: Buffer;
  username: string | null;
  activityLogPath: string;
  /** AZOA_NODE_MCP_ALLOW_ADMIN_INVITES=1: node-admin invitations may be created (default off). */
  allowAdminInvites: boolean;
}

export class ConfigError extends Error {}

/** Accepts a bare base32 seed, an otpauth:// URI, or JSON with totpSecretBase32 / totpSecret / secret. */
export function parseTotpSecret(raw: string): Buffer {
  const text = raw.trim();
  let base32 = text;
  if (text.startsWith("otpauth://")) {
    base32 = new URL(text).searchParams.get("secret") ?? "";
  } else if (text.startsWith("{")) {
    const parsed = JSON.parse(text) as Record<string, unknown>;
    const found = parsed.totpSecretBase32 ?? parsed.totpSecret ?? parsed.secret;
    base32 = typeof found === "string" ? found : "";
  }
  registerSecret(base32);
  try {
    return base32Decode(base32);
  } catch {
    throw new ConfigError("The TOTP secret is not valid base32.");
  }
}

const LOOPBACK_HOSTS = new Set(["localhost", "127.0.0.1", "[::1]", "::1"]);

/** https only; plain http solely for a loopback host with AZOA_ALLOW_INSECURE=1 (local development against a fake node). */
function normalizeOrigin(value: string, env: NodeJS.ProcessEnv): string {
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    throw new ConfigError("AZOA_NODE_URL is not a valid URL.");
  }
  if (url.pathname !== "/" || url.search || url.hash || url.username || url.password) {
    throw new ConfigError("AZOA_NODE_URL must be the node origin only (https://host[:port], no path or credentials).");
  }
  if (url.protocol === "http:") {
    if (!LOOPBACK_HOSTS.has(url.hostname) || env.AZOA_ALLOW_INSECURE !== "1") {
      throw new ConfigError("AZOA_NODE_URL must be https. Plain http is allowed only for localhost/127.0.0.1/::1 with AZOA_ALLOW_INSECURE=1.");
    }
  } else if (url.protocol !== "https:") {
    throw new ConfigError("AZOA_NODE_URL must be an https URL.");
  }
  return url.origin;
}

/** Reads configuration from the environment only; never logs values. */
export function loadConfig(env: NodeJS.ProcessEnv = process.env): Config {
  const nodeUrl = env.AZOA_NODE_URL;
  const keyFile = env.AZOA_NODE_ADMIN_KEY_FILE;
  if (!nodeUrl) throw new ConfigError("AZOA_NODE_URL is required.");
  if (!keyFile) throw new ConfigError("AZOA_NODE_ADMIN_KEY_FILE is required.");
  const nodeOrigin = normalizeOrigin(nodeUrl, env);
  checkCredentialFile(keyFile, "key file");

  let totpSecret: Buffer;
  if (env.AZOA_NODE_ADMIN_TOTP_SECRET) {
    totpSecret = parseTotpSecret(env.AZOA_NODE_ADMIN_TOTP_SECRET);
  } else if (env.AZOA_NODE_ADMIN_TOTP_FILE) {
    checkCredentialFile(env.AZOA_NODE_ADMIN_TOTP_FILE, "TOTP file");
    totpSecret = parseTotpSecret(readFileSync(env.AZOA_NODE_ADMIN_TOTP_FILE, "utf8"));
  } else {
    throw new ConfigError("Set AZOA_NODE_ADMIN_TOTP_FILE (or AZOA_NODE_ADMIN_TOTP_SECRET).");
  }

  const passphrase = env.AZOA_KEY_PASSPHRASE ? env.AZOA_KEY_PASSPHRASE : null;
  registerSecret(passphrase);
  registerKeyMaterial(keyFile);

  return {
    nodeOrigin,
    keyFile,
    passphrase,
    totpSecret,
    username: env.AZOA_NODE_ADMIN_USERNAME || null,
    activityLogPath: env.AZOA_NODE_MCP_LOG || join(dirname(keyFile), "azoa-node-mcp.activity.jsonl"),
    allowAdminInvites: env.AZOA_NODE_MCP_ALLOW_ADMIN_INVITES === "1",
  };
}

/**
 * Registers the stored private key in the encodings that can be derived cheaply. Scrubbing is defence in depth only:
 * the primary control is that no code path puts key, seed or token into a result (see AGENTS.md §secrets).
 */
function registerKeyMaterial(keyFile: string): void {
  try {
    const parsed = JSON.parse(readFileSync(keyFile, "utf8")) as Record<string, unknown>;
    registerSecret(parsed.totpSecretBase32);
    if (typeof parsed.privateKey !== "string") return;
    registerSecret(parsed.privateKey);
    const der = Buffer.from(parsed.privateKey, "base64");
    for (const bytes of [der, der.subarray(-32)]) {
      registerSecret(bytes.toString("base64"));
      registerSecret(bytes.toString("base64url"));
      registerSecret(bytes.toString("hex"));
    }
  } catch {
    // Unreadable or malformed key files fail later, at login, with a path-only message.
  }
}
