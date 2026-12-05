import type { LedgerMember } from "../ledger.ts";
import type { Run } from "../run.ts";

const PLACEHOLDER_ID = "00000000-0000-0000-0000-000000000000";

/** Creates one tenant-owned child (user + custodial wallet) and reads it back. */
export async function createMember(run: Run, ordinal: number): Promise<LedgerMember> {
  const subject = run.name("member", ordinal);
  const step = `member-${ordinal}`;
  const path = `/api/tenant/custodial-accounts/${subject}`;
  const kept = await run.write({
    step, method: "PUT", path, idempotent: true,
    keep: (r) => ({ subject, userId: r?.userId, walletId: r?.walletId, walletAddress: r?.walletAddress, walletReady: r?.walletReady }),
  });
  if (run.dryRun) return { subject, userId: PLACEHOLDER_ID, runId: run.runId };
  const back = await run.read(`${step}-readback`, path);
  run.verify(step, Boolean(kept.userId) && back?.result?.userId === kept.userId, "GET returned a different userId than the PUT");
  run.verify(step, back?.result?.externalSubject === subject || back?.result?.ardanovaUserId === subject, "GET did not echo the externalSubject");
  const member: LedgerMember = { subject, userId: String(kept.userId), runId: run.runId, ...(kept.walletId ? { walletId: String(kept.walletId) } : {}), ...(kept.walletAddress ? { walletAddress: String(kept.walletAddress) } : {}) };
  const known = run.ledger.state.members;
  if (!known.some((m) => m.subject === subject)) { known.push(member); run.ledger.save(); }
  return member;
}

/** Reuses earlier sim members; creates only the shortfall (counted against the event cap). */
export async function ensureMembers(run: Run, wanted: number): Promise<LedgerMember[]> {
  const existing = run.ledger.state.members.slice(0, wanted);
  const created: LedgerMember[] = [];
  const missing = wanted - existing.length;
  if (missing > 0) {
    const ordinals = Array.from({ length: missing }, (_, i) => i + 1);
    await run.parallel(ordinals, 3, async (ordinal) => { created[ordinal - 1] = await createMember(run, ordinal); });
  }
  return [...existing, ...created];
}

export const unwrapOperation = (value: any): any => value?.operation ?? value;
