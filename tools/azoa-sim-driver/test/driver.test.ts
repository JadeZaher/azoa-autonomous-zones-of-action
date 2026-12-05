import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { PassThrough } from "node:stream";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { loadConfig, type SimConfig } from "../src/config.ts";
import { serve } from "../src/mcp.ts";
import { runDoctor, runScenario, formatRun, simStatus, cleanup } from "../src/service.ts";
import { API_KEY, startFakeNode, type FakeNode } from "./fakeNode.ts";

let fake: FakeNode;
let dir: string;
const configFor = (overrides: Record<string, string> = {}): SimConfig =>
  loadConfig({ AZOA_NODE_URL: fake.url, AZOA_TENANT_API_KEY: API_KEY, AZOA_TENANT_API_KEY_ID: "key-1", AZOA_SIM_LOG: join(dir, "events.jsonl"), AZOA_SIM_PACE_MS: "0", ...overrides });
const sentWrites = () => fake.requests.filter((r) => r.method !== "GET" && !r.path.endsWith("#preview"));

beforeEach(async () => { fake = await startFakeNode(); dir = mkdtempSync(join(tmpdir(), "azoa-sim-")); });
afterEach(async () => { await fake.close(); rmSync(dir, { recursive: true, force: true }); });

describe("posture gate", () => {
  it("refuses to run (and sends no write) when the node is not on a test posture", async () => {
    fake.posture.mainnet = true;
    fake.posture.bridgingDisabled = false;
    const report = await runDoctor(configFor());
    expect(report.postureSafe).toBe(false);
    const result = await runScenario(configFor(), { scenario: "members", count: 2 });
    expect(result.status).toBe("refused");
    expect(result.refusedBy?.map((c) => c.name)).toEqual(expect.arrayContaining(["real-value bridging disabled", "test network posture"]));
    expect(sentWrites()).toHaveLength(0);
  });

  it("doctor passes on testnet and reports the KYC selection gap with the principal that must fix it", async () => {
    const report = await runDoctor(configFor());
    expect(report.postureSafe).toBe(true);
    expect(report.checks.find((c) => c.name === "tenant KYC provider selection")?.detail).toMatch(/first-party login/);
    expect(report.checks.find((c) => c.name === "treasury destination")?.detail).toMatch(/genesis\/treasury/);
  });
});

describe("members and commerce flows", () => {
  it("creates members with derived idempotency keys and verifies each by read-back", async () => {
    const result = await runScenario(configFor(), { scenario: "members", count: 3, runId: "abc" });
    expect(result.status).toBe("ok");
    const puts = fake.requests.filter((r) => r.method === "PUT");
    expect(puts.map((r) => r.idempotencyKey)).toEqual(expect.arrayContaining(["zz-sim-abc-members-member-1", "zz-sim-abc-members-member-2", "zz-sim-abc-members-member-3"]));
    expect(puts.every((r) => r.authenticated)).toBe(true);
    expect(fake.requests.filter((r) => r.method === "GET" && r.path.includes("zz-sim-abc-member"))).toHaveLength(3);
    expect(simStatus(configFor()).members).toBe(3);
  });

  it("re-running the same run id repeats no write", async () => {
    await runScenario(configFor(), { scenario: "members", count: 2, runId: "same" });
    const before = sentWrites().length;
    const again = await runScenario(configFor(), { scenario: "members", count: 2, runId: "same" });
    expect(sentWrites().length).toBe(before);
    expect(again.steps.filter((s) => s.outcome === "replayed")).toHaveLength(2);
  });

  it("commerce issues invoice, payment request and receipt to two members and reads them back; pay steps are skipped", async () => {
    const result = await runScenario(configFor(), { scenario: "commerce", runId: "c1" });
    expect(result.status).toBe("ok");
    const posts = fake.requests.filter((r) => r.method === "POST").map((r) => r.path);
    expect(posts).toEqual(["/api/commercial/invoices", "/api/commercial/payment-requests", "/api/commercial/ownership-receipts/issue"]);
    expect(result.steps.filter((s) => s.outcome === "skipped").map((s) => s.step)).toEqual(["invoice-pay", "payment-request-pay"]);
    expect(fake.requests.some((r) => r.method === "GET" && r.path === "/api/commercial/invoices")).toBe(true);
  });
});

describe("caps, dry-run and failures", () => {
  it("stops at the per-run event cap", async () => {
    const result = await runScenario(configFor({ AZOA_SIM_MAX_EVENTS_PER_RUN: "2" }), { scenario: "members", count: 2, runId: "cap" });
    expect(result.status).toBe("ok");
    const capped = await runScenario(configFor({ AZOA_SIM_MAX_EVENTS_PER_RUN: "2" }), { scenario: "commerce", runId: "cap2" });
    expect(capped.status).toBe("stopped");
    expect(capped.stop?.kind).toBe("capped");
    expect(capped.writes).toBe(2);
  });

  it("enforces the per-event amount cap before sending anything", async () => {
    const result = await runScenario(configFor({ AZOA_SIM_MAX_AMOUNT: "5", AZOA_SIM_ASSET_ID: "12345" }), { scenario: "allocate", runId: "amt" });
    expect(result.stop?.kind).toBe("capped");
    expect(sentWrites()).toHaveLength(0);
  });

  it("--dry-run sends no write and no preview", async () => {
    const result = await runScenario(configFor(), { scenario: "day-in-the-life", dryRun: true, runId: "dry" });
    expect(result.status).toBe("dry-run");
    expect(fake.requests.filter((r) => r.method !== "GET")).toHaveLength(0);
    expect(result.steps.some((s) => s.outcome === "dry-run")).toBe(true);
  });

  it("an insufficient-funds response stops the scenario with a reserve-not-funded message", async () => {
    fake.allocationMode = "unfunded";
    const result = await runScenario(configFor({ AZOA_SIM_ASSET_ID: "12345" }), { scenario: "allocate", count: 2, runId: "fund" });
    expect(result.status).toBe("stopped");
    expect(result.stop?.kind).toBe("reserve_not_funded");
    expect(result.stop?.message).toMatch(/reserve not funded/i);
    expect(fake.requests.filter((r) => r.path.startsWith("/api/allocation/") && !r.path.endsWith("#preview"))).toHaveLength(1);
  });

  it("cleanup is a plan without confirm and voids nothing", async () => {
    await runScenario(configFor(), { scenario: "commerce", runId: "cl" });
    const plan = await cleanup(configFor(), false);
    expect(plan.confirmed).toBe(false);
    expect(plan.plan.voidInvoices).toHaveLength(1);
  });
});

describe("secrets", () => {
  it("never appear in results, the event log or the MCP output, even when the node echoes them", async () => {
    fake.allocationMode = "leak";
    const config = configFor({ AZOA_SIM_ASSET_ID: "12345" });
    const result = await runScenario(config, { scenario: "allocate", runId: "leak" });
    const log = readFileSync(config.logPath, "utf8");
    const rendered = formatRun(result) + JSON.stringify(result) + log;
    expect(rendered).not.toContain(API_KEY);
    expect(rendered).not.toMatch(/eyJhbGci/);
    expect(log).toContain('"keyId":"key-1"');

    const input = new PassThrough();
    const output = new PassThrough();
    let collected = "";
    output.on("data", (chunk) => { collected += chunk; });
    const done = serve(input, output, config);
    input.write(JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/call", params: { name: "sim_run", arguments: { scenario: "members" } } }) + "\n");
    input.write(JSON.stringify({ jsonrpc: "2.0", id: 2, method: "tools/call", params: { name: "sim_run", arguments: { scenario: "allocate", reason: "leak check" } } }) + "\n");
    input.write(JSON.stringify({ jsonrpc: "2.0", id: 3, method: "tools/list" }) + "\n");
    input.end();
    await done;
    const replies = collected.trim().split("\n").map((line) => JSON.parse(line)).sort((a: any, b: any) => a.id - b.id);
    expect(replies[0].result.content[0].text).toMatch(/requires a non-empty reason/);
    expect(replies[0].result.isError).toBe(true);
    expect(replies[2].result.tools.map((t: any) => t.name)).toEqual(["sim_doctor", "sim_list_scenarios", "sim_run", "sim_status", "sim_cleanup"]);
    expect(collected).not.toContain(API_KEY);
    expect(collected).not.toMatch(/eyJhbGci/);
  });
});
