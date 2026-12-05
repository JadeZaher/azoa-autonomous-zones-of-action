import readline from "node:readline";
import type { Readable, Writable } from "node:stream";
import { scrub } from "./scrub.js";
import { callTool, toolList, type ToolContext } from "./tools.js";

const SUPPORTED_VERSIONS = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

const isObject = (value: unknown): value is Record<string, unknown> => value !== null && typeof value === "object" && !Array.isArray(value);

/** Minimal MCP stdio server: newline-delimited JSON-RPC, tools only; same plumbing as devkit/plugin/server/lib/mcp.mjs. */
export function serve({ input, output, context }: { input: Readable; output: Writable; context: ToolContext }): Promise<void> {
  const send = (message: unknown): void => {
    output.write(`${scrub(JSON.stringify(message))}\n`);
  };
  const reply = (id: unknown, result: unknown): void => send({ jsonrpc: "2.0", id, result });
  const fail = (id: unknown, code: number, message: string): void => send({ jsonrpc: "2.0", id, error: { code, message } });

  async function handle(message: Record<string, unknown>): Promise<void> {
    const { id, method } = message;
    const params = isObject(message.params) ? message.params : {};
    if (method === undefined || id === undefined) return; // response or notification
    switch (method) {
      case "initialize": {
        const requested = params.protocolVersion;
        return reply(id, {
          protocolVersion: SUPPORTED_VERSIONS.includes(requested as string) ? requested : SUPPORTED_VERSIONS[0],
          capabilities: { tools: {} },
          serverInfo: { name: "azoa-node", version: "0.1.0" },
        });
      }
      case "ping":
        return reply(id, {});
      case "tools/list":
        return reply(id, { tools: toolList });
      case "tools/call": {
        const { text, isError } = await callTool(params.name as string | undefined, params.arguments, context);
        return reply(id, { content: [{ type: "text", text }], isError });
      }
      default:
        return fail(id, -32601, `Method not found: ${String(method)}`);
    }
  }

  const lines = readline.createInterface({ input });
  const pending = new Set<Promise<void>>();
  lines.on("line", (line) => {
    if (!line.trim()) return;
    let message: unknown;
    try {
      message = JSON.parse(line);
    } catch {
      return fail(null, -32700, "Parse error");
    }
    if (!isObject(message)) return fail(null, -32600, "Invalid Request");
    const work: Promise<void> = handle(message)
      .catch(() => fail(message.id ?? null, -32603, "Internal error"))
      .finally(() => pending.delete(work));
    pending.add(work);
  });
  return new Promise((resolve) => lines.on("close", () => void Promise.all(pending).then(() => resolve())));
}
