import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { randomBytes } from "node:crypto";
import { dirname } from "node:path";

export interface LedgerMember { subject: string; userId: string; walletId?: string; walletAddress?: string; runId: string }
export interface LedgerToken { assetId: string; operationId: string; runId: string }
export interface WindowEvent { t: number; amount: string; runId: string }
export interface LedgerData {
  namespace: string;
  steps: Record<string, Record<string, unknown>>;
  /** Writes sent whose outcome is not yet known: reconciled by reading back before any re-send. */
  pending: Record<string, { correlation: string; at: number }>;
  members: LedgerMember[];
  token?: LedgerToken;
  tokenPending?: { runId: string; at: number };
  invoices: { id: string; runId: string; voided?: boolean }[];
  archived: string[];
  events: WindowEvent[];
}

export interface WindowLimits { perHour: number; perDay: number; amountPerHour: bigint; amountPerDay: bigint }

const HOUR = 3_600_000;
const DAY = 24 * HOUR;

/**
 * Durable state. Every mutation is read-modify-write on the file with no await in between, and the write is
 * atomic (unique temp name + rename), so concurrent tool calls and a second process cannot interleave halfway.
 */
export class Ledger {
  private readonly path: string;
  private readonly namespace: string;
  constructor(path: string, namespace: string) {
    this.path = path;
    this.namespace = namespace;
  }

  view(): LedgerData {
    if (!existsSync(this.path)) return { namespace: this.namespace, steps: {}, pending: {}, members: [], invoices: [], archived: [], events: [] };
    const data = { pending: {}, events: [], ...JSON.parse(readFileSync(this.path, "utf8")) } as LedgerData;
    if (data.namespace !== this.namespace) throw new Error(`ledger ${this.path} belongs to another node/key; refusing to reuse its ids`);
    return data;
  }

  mutate<T>(change: (data: LedgerData) => T): T {
    const data = this.view();
    const result = change(data);
    mkdirSync(dirname(this.path), { recursive: true });
    const temp = `${this.path}.${process.pid}.${randomBytes(6).toString("hex")}.tmp`;
    writeFileSync(temp, JSON.stringify(data, null, 2));
    renameSync(temp, this.path);
    return result;
  }

  step(key: string): Record<string, unknown> | undefined { return this.view().steps[key]; }
  recordStep(key: string, output: Record<string, unknown>): void { this.mutate((d) => { d.steps[key] = output; delete d.pending[key]; }); }
  hasPending(key: string): boolean { return key in this.view().pending; }
  markPending(key: string, correlation: string): void { this.mutate((d) => { d.pending[key] = { correlation, at: Date.now() }; }); }

  /** Rolling-window cap check + reservation in one atomic step; returns the refusal, or undefined when reserved. */
  tryReserve(runId: string, amount: bigint, limits: WindowLimits, now = Date.now()): string | undefined {
    return this.mutate((d) => {
      d.events = d.events.filter((e) => now - e.t < DAY);
      const within = (ms: number) => d.events.filter((e) => now - e.t < ms);
      const hour = within(HOUR);
      const spent = (rows: WindowEvent[]) => rows.reduce((sum, e) => sum + BigInt(e.amount), 0n);
      if (hour.length >= limits.perHour) return `hourly event cap reached (${limits.perHour} writes in the last hour, AZOA_SIM_MAX_EVENTS_PER_HOUR)`;
      if (d.events.length >= limits.perDay) return `daily event cap reached (${limits.perDay} writes in the last 24h, AZOA_SIM_MAX_EVENTS_PER_DAY)`;
      if (spent(hour) + amount > limits.amountPerHour) return `hourly amount cap reached (AZOA_SIM_MAX_AMOUNT_PER_HOUR=${limits.amountPerHour})`;
      if (spent(d.events) + amount > limits.amountPerDay) return `daily amount cap reached (AZOA_SIM_MAX_AMOUNT_PER_DAY=${limits.amountPerDay})`;
      d.events.push({ t: now, amount: amount.toString(), runId });
      return undefined;
    });
  }

  addMember(member: LedgerMember): void { this.mutate((d) => { if (!d.members.some((m) => m.subject === member.subject)) d.members.push(member); }); }
  addInvoice(id: string, runId: string): void { this.mutate((d) => { if (!d.invoices.some((i) => i.id === id)) d.invoices.push({ id, runId }); }); }

  /** Atomic "create the token once": claimed (go), resume (same run), exists, or pending-other. */
  claimToken(runId: string): "claimed" | "resume" | "exists" | "pending-other" {
    return this.mutate((d) => {
      if (d.token) return "exists";
      if (d.tokenPending && d.tokenPending.runId !== runId) return "pending-other";
      const resume = d.tokenPending?.runId === runId;
      d.tokenPending = { runId, at: Date.now() };
      return resume ? "resume" : "claimed";
    });
  }
  releaseToken(runId: string): void { this.mutate((d) => { if (d.tokenPending?.runId === runId) delete d.tokenPending; }); }
  setToken(token: LedgerToken): void { this.mutate((d) => { d.token = token; delete d.tokenPending; }); }
}
