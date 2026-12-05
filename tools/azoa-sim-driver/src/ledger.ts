import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { dirname } from "node:path";

export interface LedgerMember { subject: string; userId: string; walletId?: string; walletAddress?: string; runId: string }
export interface LedgerToken { assetId: string; operationId: string; runId: string }
interface LedgerData {
  steps: Record<string, Record<string, unknown>>;
  members: LedgerMember[];
  token?: LedgerToken;
  invoices: { id: string; runId: string; voided?: boolean }[];
  archived: string[];
}

/** Durable record of completed write steps: a re-run with the same run id replays from here, sending nothing. */
export class Ledger {
  private data: LedgerData;
  private readonly path: string;
  constructor(path: string) {
    this.path = path;
    this.data = existsSync(path)
      ? { steps: {}, members: [], invoices: [], archived: [], ...JSON.parse(readFileSync(path, "utf8")) }
      : { steps: {}, members: [], invoices: [], archived: [] };
  }
  get state(): LedgerData { return this.data; }
  step(key: string): Record<string, unknown> | undefined { return this.data.steps[key]; }
  recordStep(key: string, output: Record<string, unknown>): void { this.data.steps[key] = output; this.save(); }
  save(): void {
    mkdirSync(dirname(this.path), { recursive: true });
    const temp = `${this.path}.tmp`;
    writeFileSync(temp, JSON.stringify(this.data, null, 2));
    renameSync(temp, this.path);
  }
}
