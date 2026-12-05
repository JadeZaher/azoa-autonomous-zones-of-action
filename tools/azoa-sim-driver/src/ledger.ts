import { closeSync, existsSync, mkdirSync, openSync, readFileSync, renameSync, unlinkSync, writeFileSync } from "node:fs";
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

const LOCK_STALE_MS = 30_000;
const LOCK_WAIT_MS = 15_000;
const sleep = (ms: number) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
const transient = (error: unknown) => ["EPERM", "EBUSY", "EACCES"].includes((error as NodeJS.ErrnoException)?.code ?? "");
const alive = (pid: number) => { try { process.kill(pid, 0); return true; } catch (error) { return (error as NodeJS.ErrnoException).code === "EPERM"; } };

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
    let text = "";
    for (let attempt = 0; ; attempt++) {
      try { text = readFileSync(this.path, "utf8"); break; } catch (error) { if (!transient(error) && (error as NodeJS.ErrnoException).code !== "ENOENT" || attempt >= 20) throw error; sleep(10 + Math.random() * 20); }
    }
    const data = { pending: {}, events: [], ...JSON.parse(text) } as LedgerData;
    if (data.namespace !== this.namespace) throw new Error(`ledger ${this.path} belongs to another node/key; refusing to reuse its ids`);
    return data;
  }

  /** Cross-process lock: lockfile opened with "wx", stale detection by pid + age, bounded retry with jitter, always released. */
  private withLock<T>(work: () => T): T {
    const lockPath = `${this.path}.lock`;
    mkdirSync(dirname(this.path), { recursive: true });
    const deadline = Date.now() + LOCK_WAIT_MS;
    let fd: number | undefined;
    while (fd === undefined) {
      try {
        fd = openSync(lockPath, "wx");
        writeFileSync(fd, `${process.pid}:${Date.now()}`);
      } catch (error) {
        const code = (error as NodeJS.ErrnoException).code;
        if (code !== "EEXIST" && !transient(error)) throw error;
        if (code === "EEXIST") {
          try {
            const [pid, at] = readFileSync(lockPath, "utf8").split(":").map(Number);
            if (!pid || !at || Date.now() - at > LOCK_STALE_MS || !alive(pid)) unlinkSync(lockPath);
          } catch { /* the holder just released it */ }
        }
        if (Date.now() > deadline) throw new Error("ledger is locked by another process; try again");
        sleep(5 + Math.random() * 25);
      }
    }
    try {
      return work();
    } finally {
      closeSync(fd);
      try { unlinkSync(lockPath); } catch { /* already gone */ }
    }
  }

  mutate<T>(change: (data: LedgerData) => T): T {
    return this.withLock(() => {
      const data = this.view(); // re-read INSIDE the lock
      const result = change(data);
      const temp = `${this.path}.${process.pid}.${randomBytes(6).toString("hex")}.tmp`;
      writeFileSync(temp, JSON.stringify(data, null, 2));
      for (let attempt = 0; ; attempt++) {
        try { renameSync(temp, this.path); break; } catch (error) { if (!transient(error) || attempt >= 20) { try { unlinkSync(temp); } catch { /* best effort */ } throw error; } sleep(10 + Math.random() * 30); }
      }
      return result;
    });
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
