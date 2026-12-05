import { existsSync, linkSync, mkdirSync, readFileSync, renameSync, statSync, unlinkSync, writeFileSync } from "node:fs";
import { randomBytes } from "node:crypto";
import { say, type Say } from "./nodetext.ts";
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
  /** The Simulated rail's token (its ledger is separate, and resets when the node restarts). */
  simToken?: LedgerToken;
  /** `uncertain`: a create request may have been sent without a definite refusal; reconcile before any new mint. */
  tokenPending?: { runId: string; at: number; uncertain?: string; operationId?: string };
  simTokenPending?: { runId: string; at: number; uncertain?: string; operationId?: string };
  invoices: { id: string; runId: string; voided?: boolean }[];
  archived: string[];
  events: WindowEvent[];
}

export interface WindowLimits { perHour: number; perDay: number; amountPerHour: bigint; amountPerDay: bigint }

// Read per acquisition so tests can force contention. The stale threshold applies ONLY to an unparsable lock; a parsable lock is
// taken over solely when its holder process is gone. The ceiling is the loud last resort for a holder that is alive but wedged
// (or a recycled pid): critical sections are milliseconds of synchronous work, so minutes means something is wrong.
const lockStaleMs = () => Number(process.env.AZOA_SIM_LOCK_STALE_MS) || 30_000;
const lockCeilingMs = () => Number(process.env.AZOA_SIM_LOCK_CEILING_MS) || 600_000;
const lockWaitMs = () => Number(process.env.AZOA_SIM_LOCK_WAIT_MS) || 15_000;
const sleep = (ms: number) => Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
const transient = (error: unknown) => ["EPERM", "EBUSY", "EACCES"].includes((error as NodeJS.ErrnoException)?.code ?? "");
const alive = (pid: number) => { try { process.kill(pid, 0); return true; } catch (error) { return (error as NodeJS.ErrnoException).code === "EPERM"; } };

const fieldsFor = (chain: string) => (chain === "Simulated" ? (["simToken", "simTokenPending"] as const) : (["token", "tokenPending"] as const));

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

  /**
   * Cross-process lock. The lock file is created COMPLETE (pid:time:nonce written to a unique temp file, then hard-linked into
   * place, which fails if the lock exists), so a contender never sees a half-written lock. An unparsable lock counts
   * as held until its mtime is older than the stale threshold. A lock is taken over ONLY when its holder process is provably gone
   * (time passing never counts), by renaming it to a unique name and re-checking that what we renamed is what we judged stale. Release deletes the lock only if it still carries OUR nonce.
   */
  private withLock<T>(work: () => T): T {
    const lockPath = `${this.path}.lock`;
    mkdirSync(dirname(this.path), { recursive: true });
    const nonce = randomBytes(8).toString("hex");
    const mine = `${process.pid}:${Date.now()}:${nonce}`;
    const deadline = Date.now() + lockWaitMs();
    for (let held = false; !held; ) {
      const temp = `${lockPath}.${process.pid}.${nonce}.tmp`;
      try {
        writeFileSync(temp, mine);
        linkSync(temp, lockPath); // atomic exclusive create with full content
        held = true;
      } catch (error) {
        const code = (error as NodeJS.ErrnoException).code;
        if (code !== "EEXIST" && !transient(error)) throw error;
        if (code === "EEXIST") this.takeOverIfStale(lockPath);
        if (Date.now() > deadline) throw new Error("ledger is locked by another process; try again");
        sleep(5 + Math.random() * 25);
      } finally {
        try { unlinkSync(temp); } catch { /* temp already gone or never written */ }
      }
    }
    try {
      return work();
    } finally {
      try {
        if (readFileSync(lockPath, "utf8").endsWith(`:${nonce}`)) unlinkSync(lockPath);
      } catch { /* lock already gone */ }
    }
  }

  private takeOverIfStale(lockPath: string): void {
    let seen: string;
    let ageMs: number;
    try {
      seen = readFileSync(lockPath, "utf8");
      ageMs = Date.now() - statSync(lockPath).mtimeMs;
    } catch { return; /* released meanwhile */ }
    const [pidText, atText, nonce] = seen.split(":");
    const pid = Number(pidText);
    const at = Number(atText);
    const parsable = Number.isInteger(pid) && pid > 0 && Number.isFinite(at) && Boolean(nonce);
    const holderGone = parsable && !alive(pid); // liveness, not elapsed time
    const pastCeiling = parsable && !holderGone && Date.now() - at > lockCeilingMs();
    if (pastCeiling) console.error(`azoa-sim: LOCK CEILING: taking over ${lockPath} held by live pid ${pid} for over ${lockCeilingMs()} ms (wedged holder or recycled pid)`);
    if (!(holderGone || pastCeiling || (!parsable && ageMs > lockStaleMs()))) return;
    const aside = `${lockPath}.stale.${process.pid}.${randomBytes(6).toString("hex")}`;
    try { renameSync(lockPath, aside); } catch { return; /* someone else took it over first */ }
    let moved = "";
    try { moved = readFileSync(aside, "utf8"); } catch { /* fall through */ }
    if (moved === seen) { try { unlinkSync(aside); } catch { /* best effort */ } return; }
    // We moved a lock that is not the one we judged stale (its holder had just replaced it): put it back untouched.
    try { linkSync(aside, lockPath); } catch { /* another contender already holds a new lock */ }
    try { unlinkSync(aside); } catch { /* best effort */ }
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
  tryReserve(runId: string, amount: bigint, limits: WindowLimits, now = Date.now()): Say | undefined {
    return this.mutate((d) => {
      d.events = d.events.filter((e) => now - e.t < DAY);
      const within = (ms: number) => d.events.filter((e) => now - e.t < ms);
      const hour = within(HOUR);
      const spent = (rows: WindowEvent[]) => rows.reduce((sum, e) => sum + BigInt(e.amount), 0n);
      if (hour.length >= limits.perHour) return say`hourly event cap reached (${limits.perHour} writes in the last hour, AZOA_SIM_MAX_EVENTS_PER_HOUR)`;
      if (d.events.length >= limits.perDay) return say`daily event cap reached (${limits.perDay} writes in the last 24h, AZOA_SIM_MAX_EVENTS_PER_DAY)`;
      if (spent(hour) + amount > limits.amountPerHour) return say`hourly amount cap reached (AZOA_SIM_MAX_AMOUNT_PER_HOUR=${limits.amountPerHour})`;
      if (spent(d.events) + amount > limits.amountPerDay) return say`daily amount cap reached (AZOA_SIM_MAX_AMOUNT_PER_DAY=${limits.amountPerDay})`;
      d.events.push({ t: now, amount: amount.toString(), runId });
      return undefined;
    });
  }

  addMember(member: LedgerMember): void { this.mutate((d) => { if (!d.members.some((m) => m.subject === member.subject)) d.members.push(member); }); }
  addInvoice(id: string, runId: string): void { this.mutate((d) => { if (!d.invoices.some((i) => i.id === id)) d.invoices.push({ id, runId }); }); }

  /** Atomic "create the token once" per chain: claimed (go), resume (same run), exists, or pending-other. */
  claimToken(runId: string, chain = "Algorand"): "claimed" | "resume" | "exists" | "pending-other" {
    const [tokenKey, pendingKey] = fieldsFor(chain);
    return this.mutate((d) => {
      if (d[tokenKey]) return "exists";
      const pending = d[pendingKey];
      if (pending && pending.runId !== runId) return "pending-other";
      const resume = pending?.runId === runId;
      d[pendingKey] = { ...(resume ? pending : {}), runId, at: Date.now() };
      return resume ? "resume" : "claimed";
    });
  }
  /** Keeps the claim and records why it is uncertain. */
  markTokenUncertain(runId: string, reason: string, chain = "Algorand"): void {
    const [, pendingKey] = fieldsFor(chain);
    this.mutate((d) => { const p = d[pendingKey]; if (p?.runId === runId) d[pendingKey] = { ...p, uncertain: reason }; });
  }
  noteTokenOperation(runId: string, operationId: string, chain = "Algorand"): void {
    const [, pendingKey] = fieldsFor(chain);
    this.mutate((d) => { const p = d[pendingKey]; if (p?.runId === runId) p.operationId = operationId; });
  }
  releaseToken(runId: string, chain = "Algorand"): void {
    const [, pendingKey] = fieldsFor(chain);
    this.mutate((d) => { if (d[pendingKey]?.runId === runId) delete d[pendingKey]; });
  }
  setToken(token: LedgerToken, chain = "Algorand"): void {
    const [tokenKey, pendingKey] = fieldsFor(chain);
    this.mutate((d) => { d[tokenKey] = token; delete d[pendingKey]; });
  }
  /** Drops a token the node no longer has (the Simulated ledger resets on a node restart). */
  forgetToken(chain: string): void { const [tokenKey] = fieldsFor(chain); this.mutate((d) => { delete d[tokenKey]; }); }
}
