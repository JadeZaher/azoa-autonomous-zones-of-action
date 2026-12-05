import { appendFileSync, mkdirSync } from "node:fs";
import { dirname } from "node:path";
import { scrub } from "./scrub.js";

export interface ActivityEntry {
  at: string;
  tool: string;
  action: string;
  target: string;
  reason: string;
  /** HTTP status of the node's answer, null when no request was made. */
  status: number | null;
  outcome: "ok" | "node-error" | "refused-locally" | "failed";
  code?: string;
}

/** Append-only JSONL, one line per write-tool call: no bodies, tokens or key material (see AGENTS.md §activity-log). */
export class ActivityLog {
  constructor(private readonly path: string) {}

  append(entry: ActivityEntry): void {
    try {
      mkdirSync(dirname(this.path), { recursive: true });
      appendFileSync(this.path, `${scrub(JSON.stringify(entry))}\n`, { encoding: "utf8", mode: 0o600 });
    } catch (error) {
      // The server-side audit remains authoritative; a full disk must not turn into a silent success claim, so say so on stderr.
      process.stderr.write(`azoa-node-mcp: activity log write failed: ${scrub(String((error as Error).message))}\n`);
    }
  }
}
