import { afterEach, describe, expect, it } from "vitest";
import { createHarness, type Harness } from "./harness.js";

let harness: Harness;
afterEach(async () => harness?.close());

const WALLET = { chain: "algorand", label: "ops hot", reason: "test" };

describe("session flows", () => {
  it("logs in lazily on the first call and answers as the named admin", async () => {
    harness = await createHarness();
    expect(harness.node.requests).toHaveLength(0);
    const result = await harness.call("whoami");
    expect(result.isError).toBe(false);
    expect(result.json).toMatchObject({ username: "ai-operator", roles: ["operations", "custody-operator"], nodeUrl: expect.stringMatching(/^http:\/\/127\.0\.0\.1:/) });
    expect(harness.session.loginCount).toBe(1);
    expect(harness.node.count("POST", "/api/node-admin/auth/session")).toBe(1);
  });

  it("serialises parallel first calls into one login", async () => {
    harness = await createHarness();
    const results = await Promise.all(Array.from({ length: 5 }, () => harness.call("whoami")));
    expect(results.every((entry) => !entry.isError)).toBe(true);
    expect(harness.node.count("POST", "/api/node-admin/auth/challenge")).toBe(1);
    expect(harness.session.loginCount).toBe(1);
  });

  it("re-logs in exactly once before a write once the session is older than the recency guard", async () => {
    harness = await createHarness();
    expect((await harness.call("custody_wallet_create", WALLET)).isError).toBe(false);
    expect(harness.session.loginCount).toBe(1);
    harness.clock.advance(9 * 60_000); // session (15 min) still valid, recent window (10 min) nearly gone
    expect((await harness.call("custody_wallet_create", WALLET)).isError).toBe(false);
    expect(harness.session.loginCount).toBe(2);
    expect((await harness.call("custody_wallet_create", WALLET)).isError).toBe(false);
    expect(harness.session.loginCount).toBe(2);
    expect(harness.node.stepUpResponses).toBe(0); // the guard acted first; the node never had to demand it
  });

  it("does not re-login for reads inside the session lifetime", async () => {
    harness = await createHarness();
    await harness.call("whoami");
    harness.clock.advance(9 * 60_000);
    await harness.call("custody_wallets_list");
    expect(harness.session.loginCount).toBe(1);
  });

  it("retries once after a step-up demand and then stops", async () => {
    harness = await createHarness({ recentWindowMs: 60_000 }); // node is stricter than the 8-minute guard
    await harness.call("custody_wallet_create", WALLET);
    harness.clock.advance(2 * 60_000);
    expect((await harness.call("custody_wallet_create", WALLET)).isError).toBe(false);
    expect(harness.node.stepUpResponses).toBe(1);
    expect(harness.session.loginCount).toBe(2);

    harness.node.alwaysStepUp = true; // a node that never relents: one retry, then a plain error
    const before = harness.node.count("POST", "/api/operator/custody/wallets");
    const refused = await harness.call("custody_wallet_create", WALLET);
    expect(refused.isError).toBe(true);
    expect(refused.json.error.code).toBe("STEP_UP_REQUIRED");
    expect(harness.node.count("POST", "/api/operator/custody/wallets") - before).toBe(2);
    expect(harness.session.loginCount).toBe(3);
  });

  it("re-authenticates once when the node revokes the session (401)", async () => {
    harness = await createHarness();
    await harness.call("whoami");
    for (const session of harness.node.sessions.values()) session.revoked = true;
    expect((await harness.call("whoami")).isError).toBe(false);
    expect(harness.session.loginCount).toBe(2);
  });

  it("waits for the next TOTP window when the current code was already spent", async () => {
    harness = await createHarness();
    harness.node.lastTotpStep = Math.floor(harness.clock.now() / 30_000); // e.g. the CLI used this window's code
    const result = await harness.call("whoami");
    expect(result.isError).toBe(false);
    expect(harness.node.sessionAttempts).toBe(2); // first rejected, second in the next window
    expect(harness.clock.sleeps).toHaveLength(1);
    expect(harness.clock.sleeps[0]).toBeGreaterThan(20_000);
    expect(harness.session.loginCount).toBe(1);
  });

  it("never reuses a TOTP window for two logins of its own", async () => {
    harness = await createHarness();
    await harness.call("whoami");
    for (const session of harness.node.sessions.values()) session.revoked = true;
    await harness.call("whoami"); // re-login lands in the same 30 s window: must wait first
    expect(harness.node.sessionAttempts).toBe(2);
    expect(harness.clock.sleeps.length).toBeGreaterThanOrEqual(1);
    expect(harness.session.loginCount).toBe(2);
  });

  it("stops after two bad second factors and does not hammer the account", async () => {
    harness = await createHarness();
    harness.node.lastTotpStep = 10 ** 9; // every code looks already used
    const first = await harness.call("whoami");
    expect(first.isError).toBe(true);
    expect(first.json.error.code).toBe("AUTH_FAILED");
    expect(harness.node.sessionAttempts).toBe(2);
    const second = await harness.call("whoami");
    expect(second.isError).toBe(true);
    expect(harness.node.sessionAttempts).toBe(2); // cooldown: no third attempt
  });

  it("refuses to sign a challenge for another audience", async () => {
    harness = await createHarness();
    harness.node.audienceOverride = "https://evil.example";
    const result = await harness.call("whoami");
    expect(result.isError).toBe(true);
    expect(result.json.error.code).toBe("AUDIENCE_MISMATCH");
    expect(harness.node.sessionAttempts).toBe(0);
  });
});
