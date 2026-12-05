import { appendFileSync, mkdirSync } from "node:fs";
import { dirname } from "node:path";
import { scrub } from "./redact.ts";

export interface LogEvent {
  runId: string;
  scenario: string;
  step: string;
  method: string;
  path: string;
  status: number | "dry-run" | "ledger" | "error";
  keyId: string;
  ms?: number;
  idempotencyKey?: string;
  note?: string;
  reason?: string;
}

/** Append-only JSONL request log tagged with the node origin; every line passes through the secret scrubber. */
export class EventLog {
  readonly path: string;
  private readonly secrets: readonly string[];
  private readonly node: string;
  constructor(path: string, secrets: readonly string[], node = "") {
    this.path = path;
    this.secrets = secrets;
    this.node = node;
    mkdirSync(dirname(path), { recursive: true });
  }
  append(event: LogEvent): void {
    appendFileSync(this.path, scrub(JSON.stringify({ time: new Date().toISOString(), node: this.node, ...event }), this.secrets) + "\n");
  }
}
