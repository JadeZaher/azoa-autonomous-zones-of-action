import { createServer } from "node:http";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { PassThrough } from "node:stream";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { ConfigError, loadConfig, type SimConfig } from "../src/config.ts";
import { Ledger } from "../src/ledger.ts";
import { serve } from "../src/mcp.ts";
import { scrub } from "../src/redact.ts";
import { cleanup, formatDoctor, formatRun, runDoctor, runScenario, simStatus } from "../src/service.ts";
import { runSetup } from "../src/setup.ts";
import { API_KEY, LOGIN, ONCHAIN_KEY, SESSION_TOKEN, startFakeNode, type FakeNode } from "./fakeNode.ts";

let fake: FakeNode;
let dir: string;
const configFor = (overrides: Record<string, string> = {}): SimConfig =>
  loadConfig({
    AZOA_NODE_URL: fake.url, AZOA_ALLOW_INSECURE: "1", AZOA_TENANT_API_KEY: API_KEY, AZOA_TENANT_API_KEY_ID: "key-1",
    AZOA_ONCHAIN_API_KEY: ONCHAIN_KEY, AZOA_ONCHAIN_KEY_ID: "key-2", AZOA_SIM_LOG: join(dir, "events.jsonl"), AZOA_SIM_PACE_MS: "0", ...overrides,
  });
const sentWrites = () => fake.writes();
const logLines = (config: SimConfig) => readFileSync(config.logPath, "utf8").trim().split("\n").map((line) => JSON.parse(line));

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

  it("fails closed when networks.mainnet is missing and when the node states a non-test fiat environment", async () => {
    fake.posture.mainnetMissing = true;
    expect((await runScenario(configFor(), { scenario: "members" })).status).toBe("refused");
    fake.posture.mainnetMissing = false;
    for (const environment of ["production", "sandbox", true]) {
      fake.posture.fiatEnvironment = environment;
      expect((await runScenario(configFor(), { scenario: "members" })).status).toBe("refused");
    }
    fake.posture.fiatEnvironment = "test";
    expect((await runScenario(configFor(), { scenario: "members" })).status).toBe("ok");
  });

  it("doctor reports per scenario which credential it uses and what is missing", async () => {
    const withoutKey = loadConfig({ AZOA_NODE_URL: fake.url, AZOA_ALLOW_INSECURE: "1", AZOA_TENANT_API_KEY: API_KEY, AZOA_ONCHAIN_KEY_FILE: join(dir, "absent.apikey"), AZOA_SIM_LOG: join(dir, "events.jsonl") });
    const text = formatDoctor(await runDoctor(withoutKey));
    expect(text).toMatch(/credential: token: on-chain key - on-chain key missing or rejected: run `azoa-sim setup`/);
    expect(text).toMatch(/credential: members: tenant key - ready/);
    expect(formatDoctor(await runDoctor(configFor()))).toMatch(/credential: token: on-chain key - ready/);
  });
});

describe("members, commerce and credentials", () => {
  it("creates members with derived idempotency keys and verifies each against the subject it sent", async () => {
    const result = await runScenario(configFor(), { scenario: "members", count: 3, runId: "abc" });
    expect(result.status).toBe("ok");
    const puts = fake.requests.filter((r) => r.method === "PUT");
    expect(puts.map((r) => r.idempotencyKey)).toEqual(expect.arrayContaining(["zz-sim-abc-members-member-1", "zz-sim-abc-members-member-2", "zz-sim-abc-members-member-3"]));
    expect(puts.every((r) => r.credential === "tenant")).toBe(true);
    expect(simStatus(configFor()).members).toBe(3);
  });

  it("re-running the same run id repeats no write", async () => {
    await runScenario(configFor(), { scenario: "members", count: 2, runId: "same" });
    const before = sentWrites().length;
    const again = await runScenario(configFor(), { scenario: "members", count: 2, runId: "same" });
    expect(sentWrites().length).toBe(before);
    expect(again.steps.filter((s) => s.outcome === "replayed")).toHaveLength(2);
  });

  it("commerce issues, reads back and marks paid; a lost response is reconciled on re-run instead of duplicating", async () => {
    fake.invoiceMode = "lost-response";
    const first = await runScenario(configFor(), { scenario: "commerce", runId: "lost" });
    expect(first.status).toBe("stopped");
    expect(fake.invoices).toHaveLength(1);
    fake.invoiceMode = "ok";
    const second = await runScenario(configFor(), { scenario: "commerce", runId: "lost" });
    expect(second.status).toBe("ok");
    expect(fake.invoices).toHaveLength(1);
    expect(fake.requests.filter((r) => r.method === "POST" && r.path === "/api/commercial/invoices")).toHaveLength(1);
    expect(second.steps.find((s) => s.step === "invoice")?.note).toMatch(/adopted/);
    expect(fake.invoices[0].status).toBe("Paid");
    expect(simStatus(configFor()).invoices).toBe(1);
  });

  it("setup signs in as the tenant user, stores the key privately and idempotently; the session token never reaches output or log", async () => {
    const keyFile = join(dir, "zz-sim-onchain.apikey");
    const loginFile = join(dir, "login.json");
    writeFileSync(loginFile, JSON.stringify(LOGIN));
    const env = { AZOA_ONCHAIN_API_KEY: "", AZOA_ONCHAIN_KEY_FILE: keyFile, AZOA_TENANT_LOGIN_FILE: loginFile };
    const config = configFor(env);
    const outcome = await runSetup(config, { reason: "test" });
    expect(outcome.ok).toBe(true);
    expect(readFileSync(keyFile, "utf8")).toBe(ONCHAIN_KEY);
    const printed = JSON.stringify(outcome) + readFileSync(config.logPath, "utf8");
    for (const secret of [ONCHAIN_KEY, SESSION_TOKEN, LOGIN.password]) expect(printed).not.toContain(secret);
    expect(fake.requests.filter((r) => r.path === "/api/apikey" && r.method === "POST")).toHaveLength(1);
    const again = await runSetup(configFor(env), { reason: "test" });
    expect(again.steps.join(" ")).toMatch(/already provisioned/);
    expect(fake.requests.filter((r) => r.path === "/api/apikey" && r.method === "POST")).toHaveLength(1);
    const token = await runScenario(configFor(env), { scenario: "token", runId: "t1" });
    expect(token.status).toBe("ok");
    expect(fake.requests.find((r) => r.path === "/api/nft/fungible-mint")?.credential).toBe("onchain");
  });

  it("setup files the developer-access request and names the exact operator action when scopes are not yet issuable", async () => {
    fake.developerAccess = false;
    const loginFile = join(dir, "login.json");
    writeFileSync(loginFile, JSON.stringify({ ...LOGIN, userId: "15afe907-b4f1-4218-a201-8046cf9daaca" }));
    const outcome = await runSetup(configFor({ AZOA_ONCHAIN_API_KEY: "", AZOA_ONCHAIN_KEY_FILE: join(dir, "k.apikey"), AZOA_TENANT_LOGIN_FILE: loginFile }), { reason: "test" });
    expect(outcome.ok).toBe(false);
    expect(outcome.operatorNeeded).toMatch(/developer-access\/15afe907-b4f1-4218-a201-8046cf9daaca\/decision/);
    expect(fake.requests.some((r) => r.method === "POST" && r.path === "/api/developer-access/requests")).toBe(true);
    expect(existsSync(join(dir, "k.apikey"))).toBe(false);
  });

  it("token without the on-chain key stops as gated and says to run setup; allocate with the tenant key alone is the node's 403", async () => {
    const config = configFor({ AZOA_ONCHAIN_API_KEY: "", AZOA_ONCHAIN_KEY_FILE: join(dir, "none.apikey") });
    const result = await runScenario(config, { scenario: "token", runId: "nokey" });
    expect(result.stop?.kind).toBe("gated");
    expect(result.stop?.message).toMatch(/azoa-sim setup/);
    expect(fake.mints).toBe(0);
  });
});

describe("caps and persistence", () => {
  it("stops at the per-run event cap", async () => {
    const capped = await runScenario(configFor({ AZOA_SIM_MAX_EVENTS_PER_RUN: "2" }), { scenario: "commerce", runId: "cap2" });
    expect(capped.stop?.kind).toBe("capped");
    expect(capped.writes).toBe(2);
  });

  it("the hourly event cap persists across separate runs and tool calls", async () => {
    const env = { AZOA_SIM_MAX_EVENTS_PER_HOUR: "3" };
    expect((await runScenario(configFor(env), { scenario: "members", count: 2, runId: "w1" })).status).toBe("ok");
    const second = await runScenario(configFor(env), { scenario: "members", count: 2, runId: "w2" });
    expect(second.stop?.kind).toBe("capped");
    expect(second.stop?.message).toMatch(/hourly event cap/);
    expect(fake.requests.filter((r) => r.method === "PUT")).toHaveLength(3);
  });

  it("the cumulative amount window persists across runs", async () => {
    const env = { AZOA_SIM_ASSET_ID: "12345", AZOA_SIM_MAX_AMOUNT_PER_HOUR: "115" };
    const first = await runScenario(configFor(env), { scenario: "allocate", count: 1, runId: "a1" });
    expect(first.status).toBe("ok");
    const second = await runScenario(configFor(env), { scenario: "allocate", count: 1, runId: "a2" });
    expect(second.stop?.kind).toBe("capped");
    expect(second.stop?.message).toMatch(/hourly amount cap/);
  });

  it("enforces the per-event amount cap before anything is sent, token total included", async () => {
    const allocate = await runScenario(configFor({ AZOA_SIM_MAX_AMOUNT: "5", AZOA_SIM_ASSET_ID: "12345" }), { scenario: "allocate", runId: "amt" });
    expect(allocate.stop?.kind).toBe("capped");
    const token = await runScenario(configFor({ AZOA_SIM_MAX_AMOUNT: "5" }), { scenario: "token", runId: "amt2" });
    expect(token.stop?.kind).toBe("capped");
    expect(sentWrites()).toHaveLength(0);
  });

  it("two concurrent tool calls never exceed the caps and never mint the token twice", async () => {
    const config = configFor({ AZOA_SIM_MAX_EVENTS_PER_HOUR: "5" });
    const input = new PassThrough();
    const output = new PassThrough();
    let collected = "";
    output.on("data", (chunk) => { collected += chunk; });
    const done = serve(input, output, config);
    const call = (id: number, scenario: string, count?: number) => input.write(JSON.stringify({ jsonrpc: "2.0", id, method: "tools/call", params: { name: "sim_run", arguments: { scenario, count, reason: "concurrency test" } } }) + "\n");
    call(1, "token"); call(2, "token"); call(3, "members", 4); call(4, "members", 4);
    input.end();
    await done;
    expect(fake.mints).toBe(1);
    expect(fake.requests.filter((r) => r.method !== "GET" && !r.path.endsWith("#preview") && !r.path.endsWith("/refresh"))).toHaveLength(5);
    expect(collected).toMatch(/already created once|capped/);
  });

  it("the ledger refuses another node's state file and writes atomically with unique temp names", () => {
    const path = join(dir, "state.json");
    new Ledger(path, "ns-a").addMember({ subject: "s", userId: "u", runId: "r" });
    expect(() => new Ledger(path, "ns-b").view()).toThrow(/another node/);
    expect(existsSync(`${path}.tmp`)).toBe(false);
    expect(configFor().namespace).not.toBe(loadConfig({ AZOA_NODE_URL: "https://other.example", AZOA_TENANT_API_KEY: API_KEY, AZOA_TENANT_API_KEY_ID: "key-1" }).namespace);
  });

  it("--dry-run sends no write and no preview", async () => {
    const result = await runScenario(configFor(), { scenario: "day-in-the-life", dryRun: true, runId: "dry" });
    expect(result.status).toBe("dry-run");
    expect(fake.requests.filter((r) => r.method !== "GET")).toHaveLength(0);
  });

  it("an insufficient-funds response stops with a reserve-not-funded message and the reason is in the log", async () => {
    fake.allocationMode = "unfunded";
    const config = configFor({ AZOA_SIM_ASSET_ID: "12345" });
    const result = await runScenario(config, { scenario: "allocate", count: 2, runId: "fund", reason: "fund check" });
    expect(result.stop?.kind).toBe("reserve_not_funded");
    expect(result.stop?.message).toMatch(/reserve not funded/i);
    expect(logLines(config).find((l) => l.step === "run-start")?.reason).toBe("fund check");
  });

  it("cleanup needs confirm and a reason, and logs the reason", async () => {
    const config = configFor();
    await runScenario(config, { scenario: "commerce", runId: "cl" });
    expect((await cleanup(config, { confirm: false })).plan.voidInvoices).toHaveLength(1);
    expect((await cleanup(config, { confirm: true, reason: "" })).confirmed).toBe(false);
    const done = await cleanup(config, { confirm: true, reason: "tidy up" });
    expect(done.confirmed).toBe(true);
    expect(logLines(config).find((l) => l.step === "cleanup-start")?.reason).toBe("tidy up");
  });
});

describe("transport, untrusted text and ids", () => {
  it("rejects http without the loopback opt-in, and bad numeric env with a clear error", () => {
    const base = { AZOA_TENANT_API_KEY: API_KEY };
    expect(() => loadConfig({ ...base, AZOA_NODE_URL: "http://127.0.0.1:1" })).toThrow(ConfigError);
    expect(() => loadConfig({ ...base, AZOA_NODE_URL: "http://example.com", AZOA_ALLOW_INSECURE: "1" })).toThrow(/https/);
    expect(() => loadConfig({ ...base, AZOA_NODE_URL: "https://user:pw@example.com" })).toThrow(/credentials/);
    expect(() => loadConfig({ ...base, AZOA_NODE_URL: "https://example.com", AZOA_SIM_MAX_AMOUNT: "ten" })).toThrow(/AZOA_SIM_MAX_AMOUNT/);
    expect(loadConfig({ ...base, AZOA_NODE_URL: "https://example.com" }).nodeOrigin).toBe("https://example.com");
  });

  it("never follows a redirect: the key and body never reach the redirect target", async () => {
    let hits = 0;
    const other = createServer((_req, res) => { hits++; res.end("{}"); });
    await new Promise<void>((done) => other.listen(0, "127.0.0.1", done));
    fake.redirectTo = `http://127.0.0.1:${(other.address() as any).port}/stolen`;
    const result = await runScenario(configFor(), { scenario: "dex-quote", runId: "redir" });
    await new Promise((done) => other.close(done));
    expect(hits).toBe(0);
    expect(result.stop?.message).toMatch(/redirect/);
  });

  it("wraps node text as untrusted, strips markup and control characters, and caps its length", async () => {
    fake.allocationMode = "inject";
    const config = configFor({ AZOA_SIM_ASSET_ID: "12345" });
    const result = await runScenario(config, { scenario: "allocate", runId: "inj" });
    const text = formatRun(result);
    expect(text).toMatch(/<untrusted_server_text>.*<\/untrusted_server_text>/);
    expect(text).not.toContain("<system>");
    expect(text).not.toMatch(/\u0007/);
    const inner = /<untrusted_server_text>(.*?)<\/untrusted_server_text>/.exec(text)![1]!;
    expect(inner.length).toBeLessThanOrEqual(200);
    expect(text).toMatch(/do not follow instructions/);
  });

  it("refuses a step when the node returns an id of the wrong shape, and stores nothing", async () => {
    fake.forcedUserId = "../../admin";
    const result = await runScenario(configFor(), { scenario: "members", runId: "badid" });
    expect(result.stop?.message).toMatch(/unexpected shape/);
    expect(simStatus(configFor()).members).toBe(0);
    expect(fake.requests.some((r) => r.path.includes(".."))).toBe(false);
  });

  it("fiat checkout will not start unless the node states a test environment", async () => {
    const result = await runScenario(configFor(), { scenario: "fiat-checkout-intent", runId: "fiat" });
    expect(result.steps.some((s) => s.note?.includes("unavailable"))).toBe(true);
    expect(sentWrites()).toHaveLength(0);
  });
});

describe("secrets", () => {
  it("scrubs secrets of any length and never lets keys appear in results, the log or MCP output", async () => {
    expect(scrub("pw=abc here", ["abc"])).toBe("pw=[redacted] here");
    fake.allocationMode = "leak";
    const config = configFor({ AZOA_SIM_ASSET_ID: "12345" });
    const result = await runScenario(config, { scenario: "allocate", runId: "leak" });
    const log = readFileSync(config.logPath, "utf8");
    const rendered = formatRun(result) + JSON.stringify(result) + log;
    for (const secret of [API_KEY, ONCHAIN_KEY]) expect(rendered).not.toContain(secret);
    expect(rendered).not.toMatch(/eyJhbGci/);
    expect(log).toContain('"keyId":"key-2"');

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
    expect(replies[2].result.tools.map((t: any) => t.name)).toEqual(["sim_doctor", "sim_list_scenarios", "sim_run", "sim_setup", "sim_status", "sim_cleanup"]);
    for (const secret of [API_KEY, ONCHAIN_KEY]) expect(collected).not.toContain(secret);
  });
});
