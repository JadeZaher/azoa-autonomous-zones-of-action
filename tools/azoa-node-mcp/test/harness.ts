import { mkdtempSync, readFileSync, writeFileSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { PassThrough } from "node:stream";
import { createInterface } from "node:readline";
import { encryptWithPassphrase } from "../../azoa-node-cli/src/crypto/passphrase.js";
import { exportPkcs8Der, generateEd25519KeyPair } from "../../azoa-node-cli/src/crypto/keys.js";
import { ActivityLog } from "../src/activityLog.js";
import { loadConfig } from "../src/config.js";
import { serve } from "../src/mcp.js";
import { NodeSession } from "../src/session.js";
import { FakeNode, realClock, VirtualClock } from "./fakeNode.js";

export const TOTP_SECRET_BASE32 = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";
/** 2027-01-15T10:00:05Z: five seconds into a TOTP window. */
export const START_TIME = 1_800_007_205_000;

export const ALL_PERMISSIONS = [
  "audit.read", "money.read", "money.operate", "recovery.operate", "invites.manage",
  "custody.wallets.read", "custody.wallets.create", "custody.wallets.manage", "platform.genesis",
];

export interface Harness {
  node: FakeNode;
  clock: VirtualClock;
  /** Environment for a separate server process pointed at this fake node. */
  env: Record<string, string>;
  session: NodeSession;
  directory: string;
  logPath: string;
  /** Raw private-key field of the key file and the other strings that must never appear in any output. */
  secrets: () => string[];
  /** Everything the server wrote to stdout/stderr plus every tool result text. */
  transcript: string[];
  call(tool: string, args?: Record<string, unknown>): Promise<{ text: string; isError: boolean; json: any }>;
  rpc(method: string, params?: unknown): Promise<any>;
  logLines(): any[];
  close(): Promise<void>;
}

export async function createHarness(options: { permissions?: string[]; recentWindowMs?: number; sessionMs?: number; realTime?: boolean; env?: Record<string, string>; passphrase?: string; sessionExpiresAt?: string } = {}): Promise<Harness> {
  const directory = mkdtempSync(join(tmpdir(), "azoa-node-mcp-"));
  const virtual = new VirtualClock(START_TIME);
  const clock = options.realTime ? realClock : virtual;
  const keyPair = generateEd25519KeyPair();
  const der = exportPkcs8Der(keyPair.privateKey);
  const encrypted = options.passphrase ? await encryptWithPassphrase(der, options.passphrase) : null;
  const privateKeyField = encrypted ? encrypted.ciphertext.toString("base64") : der.toString("base64");
  const keyFile = join(directory, "ai-operator.key");
  writeFileSync(keyFile, JSON.stringify({ version: 1, kind: "admin", publicKey: keyPair.publicKeyB64Url, fingerprint: keyPair.fingerprint, encryption: encrypted ? encrypted.encryption : null, privateKey: privateKeyField }));
  const totpFile = join(directory, "ai-operator.totp");
  const totpBase32 = TOTP_SECRET_BASE32;
  writeFileSync(totpFile, `${totpBase32}\n`);

  let origin = "";
  const node = new FakeNode({
    audience: () => origin,
    clock,
    publicKey: keyPair.publicKeyB64Url,
    fingerprint: keyPair.fingerprint,
    totpSecret: Buffer.from(base32ToBytes(totpBase32)),
    permissions: options.permissions ?? ALL_PERMISSIONS,
    recentWindowMs: options.recentWindowMs,
    sessionMs: options.sessionMs,
  });
  origin = await node.listen();

  const env = { AZOA_NODE_URL: origin, AZOA_NODE_ADMIN_KEY_FILE: keyFile, AZOA_NODE_ADMIN_TOTP_FILE: totpFile, AZOA_NODE_ADMIN_USERNAME: "ai-operator", AZOA_ALLOW_INSECURE: "1", ...options.env };
  const config = loadConfig(env);
  node.sessionExpiresAtOverride = options.sessionExpiresAt;
  const session = new NodeSession(config, clock);
  const logPath = config.activityLogPath;
  const input = new PassThrough();
  const output = new PassThrough();
  const transcript: string[] = [];
  const waiting = new Map<number, (message: any) => void>();
  createInterface({ input: output }).on("line", (line) => {
    transcript.push(line);
    const message = JSON.parse(line);
    waiting.get(message.id)?.(message);
  });
  const done = serve({ input, output, context: { session, config, log: new ActivityLog(logPath), now: () => clock.now() } });

  let nextId = 1;
  const rpc = (method: string, params?: unknown): Promise<any> =>
    new Promise((resolve) => {
      const id = nextId++;
      waiting.set(id, resolve);
      input.write(`${JSON.stringify({ jsonrpc: "2.0", id, method, params })}\n`);
    });

  return {
    node, clock: virtual, session, env, directory, logPath, transcript, rpc,
    secrets: () => [privateKeyField, totpBase32, ...node.issuedTokens],
    async call(tool, args = {}) {
      const reply = await rpc("tools/call", { name: tool, arguments: args });
      const { text, isError } = { text: reply.result.content[0].text as string, isError: reply.result.isError as boolean };
      return { text, isError, json: JSON.parse(text) };
    },
    logLines: () => (existsSync(logPath) ? readFileSync(logPath, "utf8").split("\n").filter(Boolean).map((line) => JSON.parse(line)) : []),
    async close() {
      input.end();
      await done;
      await node.close();
    },
  };
}

function base32ToBytes(input: string): number[] {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = "";
  for (const char of input) bits += alphabet.indexOf(char).toString(2).padStart(5, "0");
  const bytes: number[] = [];
  for (let i = 0; i + 8 <= bits.length; i += 8) bytes.push(parseInt(bits.slice(i, i + 8), 2));
  return bytes;
}
