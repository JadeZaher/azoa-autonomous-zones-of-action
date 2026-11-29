---
type: persona
name: Managing agency
role: manager tenant acting for client tenants under caps
product: managed-tenant delegation (PLAN, not built)
status: hypothesis
---

# Managing agency

**Evidence.** [E] Entirely from a plan: `conductor/tracks/managed-tenant-delegation_20261128/spec.md` (status
pending). D1 clients become business tenants; D3 approve once on device, caps and allowed payees, re-checked at
fire time, no free-standing `value:execute`; D4 manager is never a payee; D5 client-visible activity feed is the
record of truth; D6 90-day grants, revocable; D9 lower cap wins plus a node daily ceiling; D10 only `Transfer`
(and later `Refund`) delegable. Today's real seam is the 15-minute child credential (`Managers/TenantManager.cs:21`).
Every post for this reader is GATED or must be labelled as a plan. Person is [H].

## Situation
A small agency that sets up and runs finance workflows for several client businesses who do not want to.

## Job to be done
Run clients' routine payments without asking each time, while the client can see and stop everything.

## What they know from other parts of life [H]
- Property management: holds tenants' keys, a repair spend limit before calling the owner.
- Union stewardship: represents members, cannot sign for them beyond the mandate.
- Bookkeeping practices: client money accounts kept separate from the firm's own.
- Power of attorney: limited, dated, revocable.

## Vocabulary
mandate, client account, limit, retainer, standing order, sign-off, engagement letter.

## Fears and distrust
- Being accused of self-dealing; blurred client money.
- A client revoking mid-job without a clear record.
- A platform that lets them do too much (liability) or too little (useless).

## Would share a piece that
Explains mandates and caps clearly enough to put in front of a client.

## Facts that matter to them
- Not built. Use "planned" in every sentence about caps, grants and the activity feed.
