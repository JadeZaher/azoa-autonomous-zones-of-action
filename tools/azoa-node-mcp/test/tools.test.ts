import { readFileSync } from "node:fs";
import { afterEach, describe, expect, it } from "vitest";
import { ALL_PERMISSIONS, createHarness, type Harness } from "./harness.js";

let harness: Harness;
afterEach(async () => harness?.close());

describe("write gating", () => {
  it("refuses money_recover without confirm, or without a reason, before any HTTP call", async () => {
    harness = await createHarness();
    const noConfirm = await harness.call("money_recover", { action: "payout-return", id: "po_1", reason: "stuck" });
    const noReason = await harness.call("money_recover", { action: "payout-return", id: "po_1", confirm: true, reason: "  " });
    expect(noConfirm.isError && noReason.isError).toBe(true);
    expect(noConfirm.json.error.code).toBe("REFUSED_LOCALLY");
    expect(harness.node.requests).toHaveLength(0); // not even a login
    expect(harness.logLines().map((line) => line.outcome)).toEqual(["refused-locally", "refused-locally"]);
  });

  it("performs a confirmed recovery and writes one activity line without secrets", async () => {
    harness = await createHarness();
    const done = await harness.call("money_recover", { action: "payout-return", id: "po_1", confirm: true, reason: "customer asked" });
    expect(done.isError).toBe(false);
    expect(harness.node.requests.at(-1)).toMatchObject({ method: "POST", path: "/api/admin/fiat-payouts/po_1/return", body: { reason: "customer asked" } });
    expect(harness.logLines()).toEqual([expect.objectContaining({ tool: "money_recover", action: "money.payout-return", target: "po_1", reason: "customer asked", status: 200, outcome: "ok" })]);
  });

  it("requires a reason on every write tool", async () => {
    harness = await createHarness();
    const result = await harness.call("custody_wallet_create", { chain: "algorand", label: "x" });
    expect(result.isError).toBe(true);
    expect(harness.node.requests).toHaveLength(0);
  });
});

describe("api_get allow-list", () => {
  it("refuses paths outside the generated GET allow-list with no HTTP call", async () => {
    harness = await createHarness();
    for (const path of [
      "/api/node-admin/admins",
      "/api/admin/fiat-payouts/po_1/advance", // a POST-only route
      "/api/admin/fiat-payouts/../../node-admin/admins",
      "/api/admin/fiat-payouts/po%2F1",
      "/api/operator/tenants/t1/webhook-registration",
      "https://evil.example/api/admin/fiat-payouts",
      "/api/admin/fiat-payouts?x=1",
    ]) {
      const result = await harness.call("api_get", { path });
      expect(result.isError, path).toBe(true);
      expect(result.json.error.code).toBe("REFUSED_LOCALLY");
    }
    expect(harness.node.requests).toHaveLength(0);
  });

  it("serves an allow-listed read", async () => {
    harness = await createHarness();
    const result = await harness.call("api_get", { path: "/api/admin/fiat-payouts/po_9", query: { limit: 5 } });
    expect(result.isError).toBe(false);
    expect(result.json).toMatchObject({ id: "po_9" });
    expect(harness.node.requests.at(-1)?.path).toBe("/api/admin/fiat-payouts/po_9");
  });
});

describe("node errors", () => {
  it("surfaces PERMISSION_DENIED as a tool error with the node's code and message", async () => {
    harness = await createHarness({ permissions: ["money.read", "audit.read"] });
    const result = await harness.call("money_recover", { action: "payout-return", id: "po_1", confirm: true, reason: "try" });
    expect(result.isError).toBe(true);
    expect(result.json.error).toMatchObject({ code: "PERMISSION_DENIED", message: "Missing money.operate.", status: 403 });
    expect(result.json.error.hint).toMatch(/fixed server-side/);
    expect(harness.logLines().at(-1)).toMatchObject({ outcome: "node-error", status: 403, code: "PERMISSION_DENIED" });
  });

  it("maps CUSTODY_DISABLED to a clear message", async () => {
    harness = await createHarness();
    harness.node.custodyDisabled = true;
    const result = await harness.call("custody_wallet_create", { chain: "algorand", label: "x", reason: "setup" });
    expect(result.json.error.code).toBe("CUSTODY_DISABLED");
    expect(result.json.error.hint).toMatch(/disabled/i);
  });
});

describe("reads and invitations", () => {
  it("money_read maps resources to GET routes and demands ids for lookups", async () => {
    harness = await createHarness();
    expect((await harness.call("money_read", { resource: "fiat-payouts", query: { limit: 10 } })).isError).toBe(false);
    expect(harness.node.requests.at(-1)?.path).toBe("/api/admin/fiat-payouts");
    expect((await harness.call("money_read", { resource: "fiat-payout-accounts" })).json.error.code).toBe("REFUSED_LOCALLY");
  });

  it("invitation_create returns the one-time URL to the caller but never logs it", async () => {
    harness = await createHarness();
    const result = await harness.call("invitation_create", { kind: "dapp-builder", email: "a@b.example", reason: "onboarding" });
    expect(result.json.inviteUrl).toContain("/invite#");
    const log = readFileSync(harness.logPath, "utf8");
    expect(log).not.toContain("one-time-token-value");
    expect(log).not.toContain("a@b.example");
  });

  it("audit_tail filters by prefix and audit_verify recomputes the chain locally", async () => {
    harness = await createHarness();
    harness.node.addAuditRow("admin:1", "custody.wallet.create", "w1");
    harness.node.addAuditRow("admin:1", "invitation.create", "i1");
    harness.node.addAuditRow("admin:1", "custody.wallet.archive", "w1");
    const tail = await harness.call("audit_tail", { actionPrefix: "custody.", limit: 5 });
    expect(tail.json.rows.map((row: { action: string }) => row.action)).toEqual(["custody.wallet.create", "custody.wallet.archive"]);
    const verify = await harness.call("audit_verify");
    expect(verify.json).toMatchObject({ server: { ok: true, verifiedThroughSeq: 3 }, local: { ok: true, verifiedThroughSeq: 3 } });
  });

  it("node_status reports each section independently", async () => {
    harness = await createHarness({ permissions: [] });
    const status = await harness.call("node_status");
    expect(status.json.health).toEqual({ status: 200 });
    expect(status.json.registration).toEqual({ mode: "InviteOnly" });
    expect(status.json.custody.error.code).toBe("PERMISSION_DENIED");
  });

  it("tools/list exposes the full tool set", async () => {
    harness = await createHarness();
    const reply = await harness.rpc("tools/list");
    expect(reply.result.tools.map((tool: { name: string }) => tool.name)).toEqual([
      "whoami", "node_status", "custody_wallets_list", "custody_wallet_create", "custody_wallet_update", "custody_wallet_archive",
      "custody_wallet_transfer_custodian", "invitations_list", "invitation_create", "invitation_revoke", "money_read", "money_recover",
      "platform_genesis_status", "platform_genesis_authorize_accept", "platform_genesis_continue", "platform_genesis_preview",
      "platform_genesis_confirm", "onramp_partition_set", "price_schedule_register", "audit_tail", "audit_verify", "api_get",
    ]);
  });
});

describe("secret hygiene", () => {
  it("never emits key material, the TOTP seed or codes, or session tokens in any output or log", async () => {
    harness = await createHarness({ permissions: ["money.read", "audit.read", "custody.wallets.read", "custody.wallets.create"] });
    await harness.call("whoami");
    await harness.call("custody_wallet_create", { chain: "algorand", label: "x", reason: "r" });
    harness.clock.advance(9 * 60_000);
    await harness.call("custody_wallet_create", { chain: "algorand", label: "y", reason: "r" });
    await harness.call("money_recover", { action: "payout-return", id: "po_1", confirm: true, reason: "denied path" });
    await harness.call("api_get", { path: "/api/node-admin/admins" });
    await harness.call("node_status");

    const secrets = harness.secrets();
    expect(secrets.length).toBeGreaterThanOrEqual(4); // key, seed, 2+ codes, 2+ tokens
    const everything = [...harness.transcript, readFileSync(harness.logPath, "utf8")].join("\n");
    for (const secret of secrets) expect(everything, "a secret leaked").not.toContain(secret);
  });
});

describe("platform genesis tools", () => {
  const id = "a".repeat(64);
  const accept = { id, version: 5, maxNetworkFeeBaseUnits: "10000", maxMinimumBalanceBaseUnits: "100000", expectedPayerAddress: "RESERVE", reason: "genesis go-live" };

  it("reads status with picked fields, then authorizes and accepts in one logged call without broadcasting", async () => {
    harness = await createHarness();
    const status = await harness.call("platform_genesis_status", { id });
    expect(status.json).toMatchObject({ version: 5, state: "AwaitingConsent", walletAddress: "RESERVE" });
    expect(status.json.secretInternal).toBeUndefined();
    const done = await harness.call("platform_genesis_authorize_accept", accept);
    expect(done.isError).toBe(false);
    const sent = harness.node.requests.at(-1)!;
    expect(sent).toMatchObject({ method: "POST", path: `/api/admin/platform-token/creation/${id}/authorize-and-accept` });
    expect(sent.body).toMatchObject({ version: 5, maxNetworkFeeBaseUnits: "10000", maxMinimumBalanceBaseUnits: "100000", expectedPayerAddress: "RESERVE" });
    expect((sent.body as { requestId: string }).requestId).toMatch(/^[0-9a-f-]{36}$/);
    expect(harness.node.requests.some((request) => request.path.endsWith("/continue"))).toBe(false);
    expect(harness.logLines().at(-1)).toMatchObject({ tool: "platform_genesis_authorize_accept", target: id, status: 202, outcome: "ok" });
  });

  it("refuses malformed caps locally before any HTTP call", async () => {
    harness = await createHarness();
    for (const bad of [{ maxNetworkFeeBaseUnits: "1e4" }, { maxMinimumBalanceBaseUnits: "-1" }, { expectedPayerAddress: "" }, { version: undefined }]) {
      expect((await harness.call("platform_genesis_authorize_accept", { ...accept, ...bad })).json.error.code).toBe("REFUSED_LOCALLY");
    }
    expect(harness.node.requests).toHaveLength(0);
  });

  it("continue broadcasts, so it refuses without confirmIrreversible: true and sends nothing", async () => {
    harness = await createHarness();
    const refused = await harness.call("platform_genesis_continue", { id, version: 7, reason: "go" });
    expect(refused.json.error.code).toBe("REFUSED_LOCALLY");
    expect(refused.json.error.message).toMatch(/irreversible/);
    expect(harness.node.requests).toHaveLength(0);
    const done = await harness.call("platform_genesis_continue", { id, version: 7, confirmIrreversible: true, reason: "go" });
    expect(done.isError).toBe(false);
    expect(harness.node.requests.at(-1)).toMatchObject({ path: `/api/admin/platform-token/creation/${id}/continue` });
  });

  it("preview is a picked read; confirm sends the retyped definition once and refuses locally without consent or a valid total and network", async () => {
    harness = await createHarness();
    const preview = await harness.call("platform_genesis_preview", { id });
    expect(preview.json).toMatchObject({ wouldSucceed: true, networkFeeBaseUnits: "1000", validUntilPosition: "1100" });
    expect(preview.json.secretInternal).toBeUndefined();
    const confirm = { id, version: 5, expectedTotalBaseUnits: "1000000000000000", expectedNetwork: "Mainnet", confirmIrreversible: true, reason: "owner approved" };
    for (const bad of [{ confirmIrreversible: false }, { expectedTotalBaseUnits: "1e15" }, { expectedNetwork: "mainnet-beta" }])
      expect((await harness.call("platform_genesis_confirm", { ...confirm, ...bad })).json.error.code).toBe("REFUSED_LOCALLY");
    expect(harness.node.requests.some((request) => request.path.endsWith("/confirm"))).toBe(false);
    const done = await harness.call("platform_genesis_confirm", confirm);
    expect(done.isError).toBe(false);
    const sent = harness.node.requests.at(-1)!;
    expect(sent).toMatchObject({ method: "POST", path: `/api/admin/platform-token/creation/${id}/confirm` });
    expect(sent.body).toMatchObject({ version: 5, confirmIrreversible: true, expectedTotalBaseUnits: "1000000000000000", expectedNetwork: "Mainnet" });
    expect(done.json).toMatchObject({ state: "Completed" });
  });
  it("on-ramp budget and price are confirmed, validated locally, sent exactly, and answered picked", async () => {
    harness = await createHarness({ permissions: [...ALL_PERMISSIONS, "governance.write"] });
    const budget = { budgetBaseUnits: "10000000000000", confirm: true, reason: "owner approved" };
    for (const bad of [{ confirm: false }, { budgetBaseUnits: "1.5" }, { budgetBaseUnits: "1e13" }])
      expect((await harness.call("onramp_partition_set", { ...budget, ...bad })).json.error.code).toBe("REFUSED_LOCALLY");
    expect(harness.node.requests.some((request) => request.path.endsWith("/partitions"))).toBe(false);
    const set = await harness.call("onramp_partition_set", budget);
    expect(set.isError).toBe(false);
    expect(harness.node.requests.at(-1)).toMatchObject({ method: "POST", path: "/api/admin/platform-token/partitions", body: { partitions: { "on-ramp": "10000000000000" } } });
    expect(set.json.reserveAddress).toBeUndefined();

    const price = { chainType: "Algorand", assetId: "777", unitsPerMinorUnit: "100", source: "treasury memo", expectedCurrentVersion: 2, confirm: true, reason: "owner approved" };
    for (const bad of [{ confirm: false }, { unitsPerMinorUnit: "1e2" }, { unitsPerMinorUnit: "0.0" }, { assetId: "../x" }])
      expect((await harness.call("price_schedule_register", { ...price, ...bad })).json.error.code).toBe("REFUSED_LOCALLY");
    const registered = await harness.call("price_schedule_register", price);
    expect(registered.isError).toBe(false);
    expect(harness.node.requests.at(-1)).toMatchObject({ method: "POST", path: "/api/operator/fiat/price-schedule",
      body: { chainType: "Algorand", assetId: "777", currencyCode: "USD", unitsPerMinorUnit: "100", source: "treasury memo", expectedCurrentVersion: 2 } });
    expect(registered.json).toMatchObject({ version: 3, status: "Active" });
    expect(registered.json.registeredByUserId).toBeUndefined();
  });
});

