import { expectId, seg } from "../ids.ts";
import { say } from "../nodetext.ts";
import type { LedgerMember } from "../ledger.ts";
import type { Run } from "../run.ts";

const PLACEHOLDER_ID = "00000000-0000-0000-0000-000000000000";

/** Creates one tenant-owned child (user + custodial wallet) and reads it back against what the driver sent. */
export async function createMember(run: Run, ordinal: number): Promise<LedgerMember> {
  const subject = run.name("member", ordinal);
  const step = `member-${ordinal}`;
  const path = `/api/tenant/custodial-accounts/${seg(subject)}`;
  const kept = await run.write({
    step, method: "PUT", path, idempotent: true,
    keep: (r) => ({
      subject,
      userId: expectId("guid", r?.userId, step),
      ...(r?.walletId ? { walletId: expectId("guid", r.walletId, step) } : {}),
      ...(typeof r?.walletAddress === "string" ? { walletAddress: expectId("safe", r.walletAddress, step) } : {}),
    }),
  });
  if (run.dryRun) return { subject, userId: PLACEHOLDER_ID, runId: run.runId };
  const userId = expectId("guid", kept.userId, step);
  const back = await run.read(`${step}-readback`, path);
  // Compare with the subject WE sent: a node that echoes a different subject, or a different user, fails the step.
  run.verify(step, back?.result?.externalSubject === subject, say`GET did not echo the externalSubject the driver sent`);
  run.verify(step, back?.result?.userId === userId, say`GET returned a different userId than the PUT`);
  const member: LedgerMember = { subject, userId, runId: run.runId, ...(kept.walletId ? { walletId: String(kept.walletId) } : {}), ...(kept.walletAddress ? { walletAddress: String(kept.walletAddress) } : {}) };
  run.ledger.addMember(member);
  return member;
}

/** Reuses earlier sim members; creates only the shortfall (counted against every cap). */
export async function ensureMembers(run: Run, wanted: number): Promise<LedgerMember[]> {
  const existing = run.ledger.view().members.slice(0, wanted);
  const created: LedgerMember[] = [];
  const missing = wanted - existing.length;
  if (missing > 0) {
    const ordinals = Array.from({ length: missing }, (_, i) => i + 1);
    await run.parallel(ordinals, 3, async (ordinal) => { created[ordinal - 1] = await createMember(run, ordinal); });
  }
  return [...existing, ...created];
}

export const unwrapOperation = (value: any): any => value?.operation ?? value;
