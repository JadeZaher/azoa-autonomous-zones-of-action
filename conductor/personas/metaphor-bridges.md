---
type: reference
title: Metaphor bridges per reader
status: hypothesis
---

# Metaphor bridges

Each bridge joins an AZOA mechanism to a domain the reader already lives in. Format per row:
**AZOA side ↔ other domain** · insight · **where it breaks** (must appear in the post) · literal core + backing file.
Bridges are allegory: never present the other domain as a real AZOA tenant, partner or deployment
(`conductor/content/editorial-rules.md` R1). IDs (`OP-1`...) are used by the calendar.

Code paths are repo-relative. "PLAN" marks bridges whose literal core is not built.

## Node operator (`node-operator.md`)

- **OP-1 Root key ↔ a building's master key in the superintendent's safe.** Insight: the strongest key is the one used least; every use is logged. Breaks: a master key can be copied at a locksmith; a lost root key has no locksmith, and today no second person must co-sign its use. Core: root alone mints an owner, four-eyes deferred — `Managers/NodeAdminManager.cs:133`, `Services/NodeAdmin/AGENTS.md:384`.
- **OP-2 Parked run ↔ a train held at a red signal.** Insight: when the line ahead is unknown, holding is the safe state; a dispatcher, not the driver, clears it. Breaks: a signal clears automatically when the block empties; a parked run waits for a human to check the outside system. Core: `AwaitingReconciliation` / `Parked` steps and operator requeue/cancel — `Services/Sagas/AGENTS.md:79-112`.
- **OP-3 Fail-closed gate ↔ a fire door that closes when power fails.** Insight: the failure mode decides safety, not the normal path. Breaks: a fire door still opens from inside; a fail-closed check offers no override, the operator must fix the cause. Core: production config selects an unavailable KYC provider rather than the fake one — `Providers/Kyc/AGENTS.md:9-13`; `SelfRegistrationPolicy` returns 403 — `Controllers/UserController.cs:40-44`.
- **OP-4 Tenant isolation ↔ who holds the keys to a shared workshop.** Insight: each group has its own bench key; the warden has the building key but does not use members' tools. Breaks: in a workshop the warden can see everything on the benches; what an operator can read on a node depends on role, and the post must say which roles see what. Core: tenant API keys with fixed scopes, operator surface separate — `uxqa/fixtures/tenant-designer.md`, `Providers/Kyc/AGENTS.md:11`.
- **OP-5 Transparency checkpoint ↔ a page number and seal on the incident book.** Insight: a seal shows the page was not swapped later. Breaks: a hash shows content matched at checkpoint time; it does not show the content was true. Verify scope before publishing. Core: `NodeTransparencyContentHash.Compute("audit-checkpoint", …)` — `Controllers/NodeTransparencyController.cs:75`.

## Group treasurer / marketplace owner (`tenant-owner.md`)

- **TR-1 Idempotent settlement ↔ a numbered receipt book.** Insight: stub 0412 can only be written once; a second "0412" is visibly a duplicate. Breaks: a paper book cannot stop you writing 0412 twice; the node refuses or replays the first result. Core: browser keeps one request key per checkout across reloads — `frontend/src/lib/persisted-request-key.ts:17-49`; run admission by key — `Services/Actions/AGENTS.md`.
- **TR-2 Child credential under scopes ↔ a petty-cash float.** Insight: hand out a small, counted float for one purpose and one shift, not the safe combination. Breaks: a float is money; a child credential is permission, it holds no funds and caps are not yet enforced per credential (caps are PLAN). Core: 15-minute TTL — `Managers/TenantManager.cs:21`; scopes are the intersection — `Services/Consent/AGENTS.md:50`.
- **TR-3 Compensation ↔ reversing entries in the ledger.** Insight: you do not rub out a wrong entry; you post the opposite one, dated. Breaks: a bookkeeper reverses by hand weeks later; the engine unwinds earlier steps at once and atomically. Core: `Services/Sagas/AGENTS.md` §compensation-atomicity (lines ~170-191).
- **TR-4 Durable wait ↔ a kitchen ticket on the rail.** Insight: the order waits visibly until the course is fired; nothing is plated early. Breaks: a ticket can fall off the rail; a durable wait is persisted and survives restarts. Core: `frontend/src/content/workflows.ts:523` guide plus saga timers `Services/Sagas/AGENTS.md:79-98` (timer-`Parked`).
- **TR-5 Consent record ↔ the minutes that record a vote.** Insight: "we agreed" means nothing without the minute. Breaks: minutes are written after; a consent record is written at the moment of grant and revocation. Core: `consent.revoked` events — `Services/Consent/AGENTS.md:24-41`.

## Finance approver (`finance-approver.md`)

- **FA-1 Preview-then-pin of a published hash ↔ signing the page proofs before a print run.** Insight: you sign proof v3; if the printer gets v4 the job stops. Breaks: it binds only for runs that acknowledge economic effects and send the hash they previewed; not every run. Core: `Managers/ActionManager.cs:1732,1766`; preview is a GET — `Controllers/ActionController.cs:188`.
- **FA-2 Preview is read-only ↔ a quote versus an invoice.** Insight: asking for a quote never commits you. Breaks: a quote may expire or change price; the preview binds to a hash, not a price promise from a third party. Core: `[HttpGet("{id:guid}/preview")]` — `Controllers/ActionController.cs:188`.
- **FA-3 Separation of duties ↔ two signatures on a cheque.** Insight: the person who writes it is not the one who signs it. Breaks: AZOA does not enforce author/approver separation today; four-eyes is deferred. The post must say so. Core: `Services/NodeAdmin/AGENTS.md:384`; what exists: tenant key cannot self-approve KYC — `Providers/Kyc/AGENTS.md:11`.
- **FA-4 Approve once, run under caps ↔ a construction draw schedule.** Insight: the lender approves the schedule once; each draw still needs the stage inspected and stays under the line. Breaks: PLAN; nothing enforces caps yet. Core: `conductor/tracks/managed-tenant-delegation_20261128/spec.md` D3, D9.
- **FA-5 Reconcile before resend ↔ calling the bank before re-sending a wire.** Insight: you ask "did it arrive?" before sending again. Breaks: claims about FedNow must quote the fetched Operating Procedures (status inquiry, new message ID); do not paraphrase from memory. Core: `Services/Sagas/AGENTS.md:106-112`.

## Integrating developer (`integrating-developer.md`)

- **DV-1 Idempotency key ↔ a parcel tracking number printed before the label.** Insight: if the printer jams and you reprint, the same number means one parcel. Breaks: carriers may still ship two boxes; the node replays or refuses, it does not "merge" two different requests with one key. Core: `frontend/src/lib/persisted-request-key.ts:17` (`claimRequestKey`), `:62` (`isDefiniteRefusal`).
- **DV-2 Child credential ↔ a hotel key card for one room, one stay.** Insight: short life and narrow scope limit the damage of a lost card. Breaks: a key card's door is physical; scopes are the intersection of tenant and member grant, so the app can never do more than the member allowed. Core: `Managers/TenantManager.cs:21`, `Services/Consent/AGENTS.md:50`, `Services/Consent/DelegatedChildCredentialGate.cs:41`.
- **DV-3 Deterministic step identity ↔ an order ticket number in a POS.** Insight: reprinting ticket 57 does not cook a second meal. Breaks: the caller supplies the run key; step identities are derived, not caller keys. Core: `Services/Actions/AGENTS.md` (run admission), `Services/Sagas/AGENTS.md`.
- **DV-4 Ambiguous outcome parked ↔ a "delivery attempted" scan.** Insight: neither delivered nor lost; someone checks. Breaks: a carrier retries automatically; the node does not retry value, it parks. Core: `Services/Sagas/AGENTS.md:106`.
- **DV-5 Revocation ↔ a library card cancelled at the desk.** Insight: the next checkout fails; past loans stay on record. Breaks: an already-issued 15-minute credential is checked at the gate on use, so the post must say exactly where the check runs. Core: `Services/Consent/DelegatedChildCredentialGate.cs:41`.

## Compliance reviewer (`compliance-reviewer.md`)

- **CR-1 One identity provider per node ↔ one building inspector per jurisdiction.** Insight: the jurisdiction picks the inspector; the builder does not shop for one. Breaks: inspectors are public officials; an identity provider is a vendor chosen by the node admin, and AZOA claims no regulatory status. Core: commerce spec O5 — `conductor/tracks/marketplace-commerce_20261128/spec.md`; `Providers/Kyc/AGENTS.md`.
- **CR-2 Fake provider only in Development ↔ a training dummy that never leaves the gym.** Insight: the practice kit is physically barred from the match. Breaks: a misconfiguration could still select a real provider wrongly; the guard covers the fake one. Core: `Providers/Kyc/AGENTS.md:12-13`.
- **CR-3 Tenant cannot self-approve ↔ a referee cannot score for a team.** Insight: the role that benefits cannot rule. Breaks: this holds for KYC approval only; general four-eyes is deferred. Core: `Providers/Kyc/AGENTS.md:11`, `Services/NodeAdmin/AGENTS.md:384`.
- **CR-4 Audit trail ↔ a food-safety temperature log written at the time.** Insight: a log filled in at the end of the week is worthless. Breaks: AZOA records events as they happen; whether a checkpoint is tamper-evident beyond its content hash must be verified before claiming it. Core: `Controllers/NodeTransparencyController.cs:75`.
- **CR-5 AML lineage ↔ a customs seal number carried on every document.** Insight: follow one number from declaration to release. Breaks: lineage records which check ran; it is not a verdict that the person is safe. Core: `Services/Kyc/KycAmlLineage.cs`.

## Managing agency (`managing-agency.md`) — all PLAN

- **MA-1 Delegation grant ↔ a limited power of attorney.** Insight: dated, specific, revocable. Breaks: PLAN; and a POA is a legal instrument, a grant is a software permission. Core: spec D6 — `conductor/tracks/managed-tenant-delegation_20261128/spec.md`.
- **MA-2 Lower cap wins ↔ a property manager's repair limit and the owner's budget.** Insight: whichever limit is lower governs. Breaks: PLAN; plus a node daily ceiling that no lease has. Core: spec D9.
- **MA-3 Manager never a payee ↔ client money kept out of the firm's own account.** Insight: the agent must not pay itself from the client's pot. Breaks: PLAN. Core: spec D4.
- **MA-4 Client activity feed ↔ the owner's statement from the letting agent.** Insight: the owner sees every spend, not a summary. Breaks: PLAN; it is the record of truth, not a monthly letter. Core: spec D5.
- **MA-5 No relayed approvals ↔ a union steward cannot sign the member's grievance for them.** Insight: the member signs on their own. Breaks: PLAN. Core: spec D5 ("AZOA never accepts a client approval relayed by the manager").

## Community member (`community-member.md`)

- **CM-1 Consent grant ↔ lending a neighbour your spare key.** Insight: you decide who, and you can ask for it back. Breaks: a key can be copied; a revoked grant cannot be used again at the gate. Core: `Services/Consent/DelegatedChildCredentialGate.cs:41`.
- **CM-2 Revocation keeps history ↔ returning a library book.** Insight: the loan ends; the record that you borrowed it stays. Breaks: what history is kept and for how long is set by privacy terms; quote them. Core: `Services/Consent/AGENTS.md:24-41`; `frontend/src/app/privacy/page.tsx`.
- **CM-3 Revoke twice ↔ cancelling an already-cancelled gym fob.** Insight: nothing breaks, nothing double-counts. Breaks: none worth hiding; say it is a technical guarantee, not a feature you notice. Core: retry answers `revokedCount: 0` — `Services/Consent/AGENTS.md:40`.
- **CM-4 Settle once ↔ a raffle ticket stub.** Insight: one stub, one draw entry. Breaks: hosted node runs simulated payloads; no real money moves today. Core: `frontend/src/lib/persisted-request-key.ts`; `README.md:146`.
- **CM-5 Scope intersection ↔ a guest pass that only works on floors both host and building allow.** Insight: the app gets the overlap, never more. Breaks: a guest can tailgate; scopes cannot. Core: `Services/Consent/AGENTS.md:50`.
