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
}

/** Append-only JSONL request log; every line passes through the secret scrubber. */
export class EventLog {
  readonly path: string;
  private readonly secrets: readonly string[];
  constructor(path: string, secrets: readonly string[]) {
    this.path = path;
    this.secrets = secrets;
    mkdirSync(dirname(path), { recursive: true });
  }
  append(event: LogEvent): void {
    appendFileSync(this.path, scrub(JSON.stringify({ time: new Date().toISOString(), ...event }), this.secrets) + "\n");
  }
}
