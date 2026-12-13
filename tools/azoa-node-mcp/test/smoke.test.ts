import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import { createInterface } from "node:readline";
import { afterEach, describe, expect, it } from "vitest";
import manifest from "../../node-admin-tools/manifest.json";
import { createHarness, type Harness } from "./harness.js";

const BUILT = new URL("../dist/index.js", import.meta.url);
let harness: Harness;
afterEach(async () => harness?.close());

// Runs the BUILT bundle as a real child process over stdio; skipped until `npm run build` has produced dist/.
describe.skipIf(!existsSync(BUILT))("built server over stdio", () => {
  it("initialize -> tools/list -> whoami", async () => {
    harness = await createHarness({ realTime: true });
    const child = spawn(process.execPath, [BUILT.pathname.replace(/^\/(\w:)/, "$1")], { env: { ...process.env, ...harness.env }, stdio: ["pipe", "pipe", "inherit"] });
    const replies = new Map<number, any>();
    createInterface({ input: child.stdout }).on("line", (line) => {
      const message = JSON.parse(line);
      replies.set(message.id, message);
    });
    const ask = async (id: number, method: string, params?: unknown): Promise<any> => {
      child.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", id, method, params })}\n`);
      for (let tries = 0; tries < 400 && !replies.has(id); tries++) await new Promise((resolve) => setTimeout(resolve, 25));
      return replies.get(id);
    };
    try {
      expect((await ask(1, "initialize", { protocolVersion: "2025-06-18", capabilities: {} })).result.serverInfo.name).toBe("azoa-node");
      expect((await ask(2, "tools/list")).result.tools.map((tool: { name: string }) => tool.name)).toEqual(manifest.tools.map((tool) => tool.name));
      const whoami = await ask(3, "tools/call", { name: "whoami", arguments: {} });
      expect(JSON.parse(whoami.result.content[0].text)).toMatchObject({ username: "ai-operator", roles: ["operations", "custody-operator"] });
    } finally {
      child.stdin.end();
      child.kill();
    }
  });
});
