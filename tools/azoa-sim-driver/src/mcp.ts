#!/usr/bin/env node
import readline from "node:readline";
import { loadConfig, type SimConfig } from "./config.ts";
import { scrub } from "./redact.ts";
import { cleanup, formatDoctor, formatRun, listScenarios, runDoctor, runScenario, simStatus } from "./service.ts";

const TOOLS = [
  { name: "sim_doctor", description: "Check node posture (testnet, real-value off), tenant key, KYB, funding. Read-only.", inputSchema: { type: "object", properties: {} } },
  { name: "sim_list_scenarios", description: "List scenarios with principal, gates and routes.", inputSchema: { type: "object", properties: {} } },
  {
    name: "sim_run",
    description: "Run a test scenario against the test-posture node as the zz-sim tenant. Requires a reason. Honours event and amount caps.",
    inputSchema: {
      type: "object",
      properties: { scenario: { type: "string" }, count: { type: "integer", minimum: 1 }, dryRun: { type: "boolean" }, reason: { type: "string", minLength: 1 } },
      required: ["scenario", "reason"],
    },
  },
  { name: "sim_status", description: "Ledger and per-run write counts from the local event log.", inputSchema: { type: "object", properties: {} } },
  { name: "sim_cleanup", description: "Void open sim invoices; other objects are archived locally only. Without confirm=true it only reports the plan.", inputSchema: { type: "object", properties: { confirm: { type: "boolean" } }, required: ["confirm"] } },
];

export async function callTool(name: string, args: Record<string, any>, config: SimConfig): Promise<{ text: string; isError: boolean }> {
  const secrets = [config.apiKey];
  try {
    switch (name) {
      case "sim_doctor": return { text: scrub(formatDoctor(await runDoctor(config)), secrets), isError: false };
      case "sim_list_scenarios": return { text: JSON.stringify(listScenarios()), isError: false };
      case "sim_run": {
        const reason = typeof args.reason === "string" ? args.reason.trim() : "";
        if (!reason) return { text: "sim_run requires a non-empty reason.", isError: true };
        const result = await runScenario(config, { scenario: String(args.scenario), count: typeof args.count === "number" ? args.count : undefined, dryRun: args.dryRun === true });
        return { text: scrub(`reason: ${reason.slice(0, 200)}\n${formatRun(result)}`, secrets), isError: result.status === "error" || result.status === "refused" };
      }
      case "sim_status": return { text: JSON.stringify(simStatus(config)), isError: false };
      case "sim_cleanup": return { text: scrub(JSON.stringify(await cleanup(config, args.confirm === true)), secrets), isError: false };
      default: return { text: `Unknown tool ${name}`, isError: true };
    }
  } catch (error) {
    return { text: scrub(error instanceof Error ? error.message : String(error), secrets), isError: true };
  }
}

/** Minimal newline-delimited JSON-RPC stdio MCP server (mirrors devkit/plugin/server/lib/mcp.mjs, tools only). */
export function serve(input: NodeJS.ReadableStream, output: NodeJS.WritableStream, config: SimConfig): Promise<void> {
  const send = (message: unknown) => output.write(scrub(JSON.stringify(message), [config.apiKey]) + "\n");
  const lines = readline.createInterface({ input });
  const pending = new Set<Promise<unknown>>();
  lines.on("line", (line) => {
    if (!line.trim()) return;
    let message: any;
    try { message = JSON.parse(line); } catch { return send({ jsonrpc: "2.0", id: null, error: { code: -32700, message: "Parse error" } }); }
    const work = (async () => {
      const { id, method, params } = message;
      if (id === undefined) return;
      if (method === "initialize") return send({ jsonrpc: "2.0", id, result: { protocolVersion: params?.protocolVersion ?? "2025-06-18", capabilities: { tools: {} }, serverInfo: { name: "azoa-sim-driver", version: "0.1.0" } } });
      if (method === "ping") return send({ jsonrpc: "2.0", id, result: {} });
      if (method === "tools/list") return send({ jsonrpc: "2.0", id, result: { tools: TOOLS } });
      if (method === "tools/call") {
        const { text, isError } = await callTool(params?.name, params?.arguments ?? {}, config);
        return send({ jsonrpc: "2.0", id, result: { content: [{ type: "text", text }], isError } });
      }
      send({ jsonrpc: "2.0", id, error: { code: -32601, message: `Method not found: ${method}` } });
    })().catch(() => send({ jsonrpc: "2.0", id: message.id ?? null, error: { code: -32603, message: "Internal error" } })).finally(() => pending.delete(work));
    pending.add(work);
  });
  return new Promise((done) => lines.on("close", () => Promise.all(pending).then(() => done())));
}

if (process.argv[1] && /mcp.ts$/.test(process.argv[1])) {
  await serve(process.stdin, process.stdout, loadConfig());
}
