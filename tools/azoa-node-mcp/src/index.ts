// MCP stdio entry. Logs go to stderr only; stdout is the protocol channel. See AGENTS.md.
import { ActivityLog } from "./activityLog.js";
import { ConfigError, loadConfig } from "./config.js";
import { serve } from "./mcp.js";
import { scrub } from "./scrub.js";
import { NodeSession } from "./session.js";

for (const event of ["uncaughtException", "unhandledRejection"] as const) {
  process.on(event, (error) => process.stderr.write(`azoa-node-mcp: ${scrub(String((error as Error)?.message ?? error))}\n`));
}

try {
  const config = loadConfig();
  const session = new NodeSession(config);
  await serve({ input: process.stdin, output: process.stdout, context: { session, config, log: new ActivityLog(config.activityLogPath), now: () => Date.now() } });
} catch (error) {
  process.stderr.write(`azoa-node-mcp: ${scrub(error instanceof ConfigError ? error.message : `failed to start: ${(error as Error).message}`)}\n`);
  process.exit(1);
}
