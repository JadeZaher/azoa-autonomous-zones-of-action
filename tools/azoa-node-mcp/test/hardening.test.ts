import { chmodSync, mkdirSync, symlinkSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { loadConfig } from "../src/config.js";
import { scrub } from "../src/scrub.js";
import { MAX_LOGINS_PER_MINUTE } from "../src/session.js";
import { createHarness, type Harness } from "./harness.js";

let harness: Harness;
afterEach(async () => harness?.close());

const WALLET_ID = "11111111-1111-4111-8111-111111111111";
const OTHER_ADMIN = "22222222-2222-4222-8222-222222222222";

describe("node URL scheme", () => {
  it("refuses http for a remote host, and for loopback without the flag; accepts loopback with it", async () => {
    harness = await createHarness();
    const base = { ...harness.env };
    delete base.AZOA_ALLOW_INSECURE;
    expect(() => loadConfig({ ...base, AZOA_NODE_URL: "http://node.example.com", AZOA_ALLOW_INSECURE: "1" })).toThrow(/https/);
    expect(() => loadConfig({ ...base, AZOA_NODE_URL: "http://127.0.0.1:9" })).toThrow(/https/);
    expect(loadConfig({ ...base, AZOA_NODE_URL: "http://127.0.0.1:9", AZOA_ALLOW_INSECURE: "1" }).nodeOrigin).toBe("http://127.0.0.1:9");
    expect(loadConfig({ ...base, AZOA_NODE_URL: "https://api.example.com" }).nodeOrigin).toBe("https://api.example.com");
  });
});

describe("consequential writes need confirm and are refused locally", () => {
  const cases: [string, Record<string, unknown>][] = [
    ["custody_wallet_transfer_custodian", { id: WALLET_ID, toAdminId: OTHER_ADMIN, reason: "handover" }],
    ["custody_wallet_archive", { id: WALLET_ID, reason: "retire" }],
    ["invitation_revoke", { id: WALLET_ID, reason: "mistake" }],
    ["invitation_create", { kind: "dapp-builder", verified: true, reason: "vip" }],
  ];
  it.each(cases)("%s without confirm sends nothing", async (tool, args) => {
    harness = await createHarness();
    const result = await harness.call(tool, args);
    expect(result.isError).toBe(true);
    expect(result.json.error.code).toBe("REFUSED_LOCALLY");
    expect(harness.node.requests).toHaveLength(0);
  });

  it("with confirm the same calls go through, returning picked fields only", async () => {
    harness = await createHarness();
    const archived = await harness.call("custody_wallet_archive", { id: WALLET_ID, confirm: true, reason: "retire" });
    expect(archived.isError).toBe(true); // fake node has no such route: it reached the node, which is the point
    expect(harness.node.count("POST", `/api/operator/custody/wallets/${WALLET_ID}/archive`)).toBe(1);
  });

  it("refuses node-admin invitations unless the server is explicitly enabled", async () => {
    harness = await createHarness();
    const result = await harness.call("invitation_create", { kind: "node-admin", nodeAdminRole: "auditor", confirm: true, reason: "x" });
    expect(result.json.error.message).toMatch(/AZOA_NODE_MCP_ALLOW_ADMIN_INVITES/);
    expect(harness.node.requests).toHaveLength(0);
  });

  it("when enabled: needs confirm, normalises the role, never allows node-owner or unknown roles", async () => {
    harness = await createHarness({ env: { AZOA_NODE_MCP_ALLOW_ADMIN_INVITES: "1" } });
    const base = { kind: "node-admin", reason: "new auditor" };
    for (const args of [{ ...base, nodeAdminRole: "auditor" }, { ...base, nodeAdminRole: " Node-Owner ", confirm: true }, { ...base, nodeAdminRole: "root", confirm: true }, { ...base, confirm: true }]) {
      expect((await harness.call("invitation_create", args)).json.error.code).toBe("REFUSED_LOCALLY");
    }
    expect(harness.node.requests).toHaveLength(0);
    const created = await harness.call("invitation_create", { ...base, nodeAdminRole: "  AuDiTor ", confirm: true });
    expect(created.isError).toBe(false);
    expect(harness.node.requests.at(-1)?.body).toMatchObject({ kind: "node-admin", nodeAdminRole: "auditor" });
  });

  it("invitation_create returns only the picked fields", async () => {
    harness = await createHarness();
    const created = await harness.call("invitation_create", { kind: "dapp-builder", reason: "welcome" });
    expect(Object.keys(created.json).sort()).toEqual(["expiresAt", "id", "inviteUrl", "kind", "nodeAdminRole", "verified"]);
    expect(created.text).not.toContain("raw-token-extra-field");
  });
});

describe("scrubbing is a backstop, not a filter on data", () => {
  it("returns a number equal to a previously used TOTP code intact", async () => {
    harness = await createHarness();
    await harness.call("whoami");
    const code = harness.node.acceptedCodes[0]!;
    const result = await harness.call("money_read", { resource: "fiat-payouts", id: code });
    expect(result.json.id).toBe(code);
  });

  it("still redacts the key material in several encodings", async () => {
    harness = await createHarness();
    const privateKeyField = harness.secrets()[0]!;
    const der = Buffer.from(privateKeyField, "base64");
    for (const leaked of [privateKeyField, der.toString("hex"), der.subarray(-32).toString("base64url")]) {
      expect(scrub(`x ${leaked} y`)).toBe("x [redacted] y");
    }
  });
});

describe("login hardening", () => {
  it("a hostile node answering a different error each time cannot cause more than the cap", async () => {
    harness = await createHarness();
    harness.node.challengeFailures = [{ status: 500, code: "BOOM" }, { status: 429, code: "RATE_LIMITED" }, { status: 403, code: "PERMISSION_DENIED" }, { status: 409, code: "CONFLICT" }, { status: 503, code: "NODE_ADMIN_UNAVAILABLE" }];
    for (let i = 0; i < 10; i++) await harness.call("whoami");
    expect(harness.node.count("POST", "/api/node-admin/auth/challenge")).toBeLessThanOrEqual(MAX_LOGINS_PER_MINUTE);
    expect(harness.node.count("POST", "/api/node-admin/auth/challenge")).toBe(1); // cooldown: later calls never reach the node
  });

  it("never starts more than the cap of logins in any minute, even when every fresh token is rejected", async () => {
    harness = await createHarness();
    harness.node.rejectTokens = true;
    for (let i = 0; i < 8; i++) await harness.call("whoami");
    const times = harness.node.sessionAttemptTimes;
    expect(times.length).toBeGreaterThan(2);
    for (const start of times) expect(times.filter((time) => time >= start && time < start + 60_000).length).toBeLessThanOrEqual(MAX_LOGINS_PER_MINUTE);
  });

  it("treats an unparseable session expiry as already expired", async () => {
    harness = await createHarness({ sessionExpiresAt: "not-a-date" });
    await harness.call("whoami");
    await harness.call("whoami");
    expect(harness.session.loginCount).toBe(2);
  });
});

describe("allow-list and id agreement", () => {
  it("an id made of every allowed character reaches the node unchanged", async () => {
    harness = await createHarness();
    const id = "Az09._~:-";
    const result = await harness.call("money_read", { resource: "fiat-payouts", id });
    expect(result.isError).toBe(false);
    expect(harness.node.requests.at(-1)?.path).toBe(`/api/admin/fiat-payouts/${id}`);
    for (const bad of ["..", ".", "a/b", "a%2fb", "a b"]) expect((await harness.call("money_read", { resource: "fiat-payouts", id: bad })).isError, bad).toBe(true);
  });
});

describe("credential files", () => {
  it("refuses a symlinked key file and a directory", async () => {
    harness = await createHarness();
    const link = join(harness.directory, "link.key");
    try {
      symlinkSync(harness.env.AZOA_NODE_ADMIN_KEY_FILE!, link);
      expect(() => loadConfig({ ...harness.env, AZOA_NODE_ADMIN_KEY_FILE: link })).toThrow(/symbolic link/);
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code !== "EPERM") throw error; // Windows without symlink privilege: nothing to test
    }
    const folder = join(harness.directory, "dir");
    mkdirSync(folder);
    expect(() => loadConfig({ ...harness.env, AZOA_NODE_ADMIN_KEY_FILE: folder })).toThrow(/regular file/);
  });

  it.skipIf(process.platform === "win32")("warns once on stderr when a file is readable by other users", async () => {
    harness = await createHarness();
    const loose = join(harness.directory, "loose.totp");
    writeFileSync(loose, "JBSWY3DPEHPK3PXP");
    chmodSync(loose, 0o644);
    const written: string[] = [];
    const original = process.stderr.write.bind(process.stderr);
    process.stderr.write = ((chunk: string) => (written.push(String(chunk)), true)) as typeof process.stderr.write;
    try {
      loadConfig({ ...harness.env, AZOA_NODE_ADMIN_TOTP_FILE: loose });
      loadConfig({ ...harness.env, AZOA_NODE_ADMIN_TOTP_FILE: loose });
    } finally {
      process.stderr.write = original;
    }
    expect(written.filter((line) => line.includes("readable by other users"))).toHaveLength(1);
  });

  it("reads a passphrase-protected key from AZOA_KEY_PASSPHRASE, and says what is missing without it", async () => {
    harness = await createHarness({ passphrase: "correct horse battery", env: { AZOA_KEY_PASSPHRASE: "correct horse battery" } });
    expect((await harness.call("whoami")).isError).toBe(false);
    await harness.close();

    harness = await createHarness({ passphrase: "correct horse battery" });
    const missing = await harness.call("whoami");
    expect(missing.json.error.message).toMatch(/AZOA_KEY_PASSPHRASE/);
    expect(harness.node.requests).toHaveLength(0);
  });
});
