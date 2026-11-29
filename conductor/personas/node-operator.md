---
type: persona
name: Node operator
role: operator / node admin
product: AZOA node
status: hypothesis
---

# Node operator

**Evidence.** [E] The operator console, node-admin RBAC and CLI are real (`uxqa/study.md`, track
`conductor/tracks/node-admin-rbac-cli_20261018`). [E] UX persona `qa-uxqa-operator`, "interrupted node
operator inspecting state only" (`uxqa/passes/05-release-readiness/personas.json`). [E] Gold tasks: recover a
lapsed operator session, find the KYC audit trail (`uxqa/study.md` config). [E] Manual KYC approval stays on
the operator surface; a tenant key "can never self-approve" (`Providers/Kyc/AGENTS.md:11`). [E] Operator
recovery surfaces for parked, dead-lettered and awaiting-reconciliation work (`Services/Sagas/AGENTS.md:79-115`). Everything about their wider life is [H].

## Situation
Runs one AZOA node for several tenants, often alone or in a two-person team, alongside other ops work. Gets
interrupted; returns to an expired session and a queue. Holds the root key and does not want to use it.

## Job to be done
Keep the node honest and boring: tenants isolated, nothing settles twice, stuck runs resolved by a human
with the facts, and a record they can show someone else.

## What they know from other parts of life [H]
- Building superintendent: who holds which keys, the key log, master key kept in a safe and almost never used.
- Night-shift duty officer: handover notes, the incident book, "if in doubt, page, don't guess".
- Lock-keeper or signal operator: interlocks that physically refuse two conflicting moves.
- Railway dispatcher: a train held at a signal is safer than one sent on a guess.

## Vocabulary
tenant, operator, root key, RBAC, audit, parked, dead-lettered, replay, health check, fail closed, rollback.
Dislikes marketing nouns ("ecosystem", "zone") without a definition.

## Fears and distrust
- Being the single point of failure; a root-key mistake that cannot be undone.
- Software that "auto-heals" by retrying money.
- Vendor lock-in; hosted dashboards they cannot self-host.
- "Trustless" (someone is always trusted; they want to know who).

## Would share a piece that
Gives them a runbook-grade explanation they can forward to a co-operator or a tenant: what the queue means,
what they may and may not do, with the file to check.

## Facts that matter to them
- Real-value bridge routes are disabled by default (`README.md:146`, `RealValueEnabled=false`).
- Recovery: saga steps that are `Parked` or `DeadLettered` (automatic retries exhausted) get operator requeue/cancel (`Services/Sagas/AGENTS.md:79-98`); runs in `AwaitingReconciliation` are resolved by `runs/{id}/reconcile` and `runs/reconcile-sweep`, which probe chain truth and then advance, retry or park, never re-broadcasting (`Services/Sagas/AGENTS.md:102-115`, `Controllers/ActionController.cs:305-312`).
- Four-eyes approval is deferred; root alone mints an owner today (`Services/NodeAdmin/AGENTS.md:384`, `Managers/NodeAdminManager.cs:133`).
- Self-hosting guide exists (`docs/NODE-HOST.md`).
- Transparency checkpoint is a content hash (`Controllers/NodeTransparencyController.cs:75`); verify what it proves before wording.
