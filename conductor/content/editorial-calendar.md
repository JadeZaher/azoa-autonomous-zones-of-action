---
type: plan
title: AZOA editorial calendar
status: draft
---

# Editorial calendar

16 briefs ranked by value = usefulness to anyone running shared money and identity for a group × credibility
from real code × ready today. Rules: `editorial-rules.md`. Readers: `conductor/personas/`. Bridges:
`conductor/personas/metaphor-bridges.md`. Existing guides are under `/workflows/<slug>` (`frontend/src/content/workflows.ts`).
Status: **READY** = can ship against `origin/main` today; **GATED** = gate named.

| # | Title | Persona | Bridge | Status |
|---|---|---|---|---|
| 1 | Number your receipts: retrying a payment without paying twice | tenant-owner | TR-1, DV-1 | READY |
| 2 | Sign the proof, then print: binding an approval to a version | finance-approver | FA-1, FA-2 | READY after fix lane |
| 3 | Ask before you resend: reconciliation for anyone who moves money | finance-approver | FA-5, OP-2 | READY (fetch FedNow doc) |
| 4 | The petty-cash float: giving an app fifteen minutes of permission | integrating-developer | TR-2, DV-2, CM-5 | READY |
| 5 | Saying stop: what changes when you withdraw permission | community-member | CM-1, CM-2 | READY |
| 6 | Hold at the signal: why stuck payments wait for a person | node-operator | OP-2, DV-4 | READY |
| 7 | Why this node is not open for sign-up yet | all evaluators | OP-3 | READY |
| 8 | Reversing entries: unwinding a three-step payment cleanly | tenant-owner | TR-3 | READY |
| 9 | Two signatures: what separation of duties needs, and what AZOA does not do yet | compliance-reviewer | FA-3, CR-3 | READY after fix lane |
| 10 | What "simulated" means on this node | all evaluators | CM-4 | READY |
| 11 | The master key in the safe: root keys and the people who hold them | node-operator | OP-1, OP-4 | READY |
| 12 | Running your own node: the first hour | node-operator | OP-4 | GATED: dry run of `docs/NODE-HOST.md` |
| 13 | One inspector per jurisdiction: how a node chooses its identity checks | compliance-reviewer | CR-1, CR-2, CR-5 | GATED: live verification confirmed |
| 14 | Sign in with your community's node | integrating-developer | DV-2, CM-1 | GATED: first relying-party client registered and issuer address live |
| 15 | Mandates and limits: acting for a client without holding their keys | managing-agency | MA-1..MA-5 | GATED: delegation stage shipped (or publish labelled as plan after owner sign-off) |
| 16 | Card payments for small marketplaces: the plan | tenant-owner | FA-4, TR-2 | GATED: commerce Phase 0 + counsel for ownership parts |

## Briefs

### 1. Number your receipts: retrying a payment without paying twice — READY
- Persona: tenant-owner (secondary: integrating-developer). Bridge: TR-1 numbered receipt book; DV-1 for the code sidebar.
- Thesis: The safest retry is one the receiving side can recognise as the same request, the way a numbered stub makes a duplicate obvious. AZOA keeps one request key per scope and user even across a page reload, so a nervous second click does not become a second payment.
- Facts: `claimRequestKey` stores one key per scope and user in `localStorage` before the request — `frontend/src/lib/persisted-request-key.ts:14,17-21`; server id remembered against the key `:26-28`; cleared by `clearSavedRequest` `:48-50`; `isDefiniteRefusal` `:62` only classifies. The action run panel keeps its own start key (`frontend/src/components/action-builder/run-panel.tsx:244-279`). Scope: run admission, not each step.
- Links: `/workflows/idempotent-requests`, `/workflows/settle-once`, `/notes/settle-once-or-not-at-all`.

### 2. Sign the proof, then print: binding an approval to a version — READY after fix lane (linked guide is being corrected)
- Persona: finance-approver. Bridge: FA-1, FA-2.
- Thesis: An approval is only meaningful if it binds to the exact version reviewed. AZOA's preview is read-only, and a value-moving run refuses to start if the workflow's published hash no longer matches the one previewed.
- Facts: `Controllers/ActionController.cs:188` (GET preview); `Managers/ActionManager.cs:1732` requires the hash only when `acknowledgeEconomicEffects` is true; `:1766` checks it whenever a hash is sent; `EnforceEconomicConsent` returns early for the action's owner (`:231-232`), so owner-run actions skip the economic consent check. Say all three limits plainly.
- Links: `/workflows/version-pinned-execution` (that guide overstates; link after the fix lane lands), `/workflows/fail-closed`.

### 3. Ask before you resend: reconciliation for anyone who moves money — READY
- Persona: finance-approver, node-operator. Bridge: FA-5, OP-2.
- Thesis: There are two honest retry styles: replay the stored answer for the same key (Stripe), or ask the system what happened before resending (FedNow). AZOA uses the first for run admission and the second for runs awaiting reconciliation.
- Facts: Stripe idempotent requests doc (fetch, quote); FedNow Operating Procedures "Duplicate Messages" (fetch, pin section: duplicate ID rejected, pacs.028 status inquiry, new ID on resend); `Services/Sagas/AGENTS.md:102-115`.
- Links: `/workflows/reconciliation-over-blind-retry`, `/workflows/settle-once`.

### 4. The petty-cash float: giving an app fifteen minutes of permission — READY
- Persona: integrating-developer, tenant-owner. Bridge: TR-2, DV-2, CM-5.
- Thesis: Hand an app a small, short-lived permission for one job instead of the keys. AZOA issues child credentials that live 15 minutes and carry only the overlap of what the tenant and the member allowed.
- Facts: `Managers/TenantManager.cs:21`; `Services/Consent/AGENTS.md:50-51`; issuing key check `Services/Consent/DelegatedChildCredentialGate.cs:41`, member consent check `:52-53`. Say caps on spend are planned, not enforced per credential.
- Links: `/workflows/least-privilege`, `/workflows/consent-records`.

### 5. Saying stop: what changes when you withdraw permission — READY
- Persona: community-member. Bridge: CM-1, CM-2 (CM-3 only with both halves of its caveat).
- Thesis: Withdrawing permission should stop future use and leave the record of past use intact. On AZOA a member revokes a grant directly, and a delegated credential stops working once the grant no longer covers the scope.
- Facts: member revoke `Controllers/ConsentController.cs:54-59` (returns the original revocation receipt); gate `Services/Consent/DelegatedChildCredentialGate.cs:52-53`; audit record `Services/Consent/AGENTS.md:39-41`. The tenant-relinquish retry answer (`revokedCount: 0`) is a documented limitation, not a guarantee. Do not claim per-step checks inside running graphs (review A-M2).
- Links: `/workflows/consent-withdrawal`, `/workflows/demonstrable-consent`.

### 6. Hold at the signal: why stuck payments wait for a person — READY
- Persona: node-operator. Bridge: OP-2, DV-4.
- Thesis: When software cannot tell whether money moved, the safe state is to stop and ask. AZOA holds such runs in `AwaitingReconciliation`; reconcile probes chain truth and then advances, retries or parks, never re-broadcasting. Saga steps that exhaust automatic retries dead-letter for operator requeue or cancel.
- Facts: saga steps that are `Parked` or `DeadLettered` (automatic retries exhausted) get operator requeue/cancel (`Services/Sagas/AGENTS.md:79-98`); runs in `AwaitingReconciliation` are resolved by `runs/{id}/reconcile` and `runs/reconcile-sweep`, which probe chain truth and then advance, retry or park, never re-broadcasting (`Services/Sagas/AGENTS.md:102-115`, `Controllers/ActionController.cs:305-312`); console routes `frontend/src/app/(dashboard)/admin/parked-runs`, `operator/(console)/parked-runs` (verify paths before linking).
- Links: `/workflows/reconciliation-over-blind-retry`, `/workflows/fail-closed`.

### 7. Why this node is not open for sign-up yet — READY
- Persona: all evaluators. Bridge: OP-3.
- Thesis: A closed door with a sign on it is better than an open one that leads nowhere. Self-registration is closed on this node by configuration; the operator provisions accounts (`Managers/UserManager.cs:434-445`, `Registration:Enabled`; Production also requires `Registration:AllowPublicSelfServiceInProduction`); here is what you can do instead.
- Facts: `Controllers/UserController.cs:40-44`; `ExternalAuthController.cs:320` (`registration_closed`). CTA: GitHub, contact. Becomes the first `/news` item.
- Links: `/notes/fail-closed-or-it-isnt-a-control`, `/contact`.

### 8. Reversing entries: unwinding a three-step payment cleanly — READY
- Persona: tenant-owner. Bridge: TR-3.
- Thesis: Bookkeepers never erase a mistake; they post the opposite entry. When a later step fails, each earlier step's compensation is enqueued atomically with its status change, so no step is marked as unwinding without its undo queued.
- Facts: `Services/Sagas/AGENTS.md:170-178` §compensation-atomicity.
- Links: `/workflows/compensating-transactions`.

### 9. Two signatures: what separation of duties needs, and what AZOA does not do yet — READY after fix lane (linked guide is being corrected)
- Persona: compliance-reviewer, finance-approver. Bridge: FA-3, CR-3.
- Thesis: Separation of duties means the person who benefits cannot approve. AZOA enforces it for identity approval today and has deferred general four-eyes approval; this is the honest map.
- Facts: `Providers/Kyc/AGENTS.md:11`; `Services/NodeAdmin/AGENTS.md:384`; `Managers/NodeAdminManager.cs:133`. Cite NIST AC-5 from the fetched control text.
- Links: `/workflows/separation-of-duties` (after fix lane corrects A-H1).

### 10. What "simulated" means on this node — READY
- Persona: all evaluators. Bridge: CM-4.
- Thesis: A demonstration should say where the stage set ends. On the hosted node real-value routes are off and fiat settlement is not enabled; this page lists what runs for real and what is simulated.
- Facts: `README.md:146`; `frontend/src/app/terms/page.tsx` §01; footer `frontend/src/components/landing/chrome.tsx:318`.
- Links: `/terms`, brief 7.

### 11. The master key in the safe: root keys and the people who hold them — READY
- Persona: node-operator. Bridge: OP-1, OP-4.
- Thesis: The strongest credential should be the least used and the most logged. AZOA separates the root key from day-to-day operator and tenant credentials; a second signer for root actions is not built yet.
- Facts: `Services/NodeAdmin/AGENTS.md:384`; `Managers/NodeAdminManager.cs:133`; track `conductor/tracks/node-admin-rbac-cli_20261018`.
- Links: `/workflows/least-privilege`.

### 12. Running your own node: the first hour — GATED (dry run of the doc)
- Persona: node-operator. Bridge: OP-4.
- Thesis: Owning the node is how a group keeps authority over its members' identity and money. This walks the self-host guide end to end.
- Facts: `docs/NODE-HOST.md`, `README.md` self-host section, `deploy/railway`. Gate: someone performs the guide on a clean machine and fixes gaps first.
- Links: `/architecture`.

### 13. One inspector per jurisdiction: how a node chooses its identity checks — GATED (live verification confirmed)
- Persona: compliance-reviewer. Bridge: CR-1, CR-2, CR-5.
- Thesis: Who checks identity should be a decision of the node admin, made once and recorded, not a per-app shopping trip. AZOA configures one KYC/KYB/AML provider per node and refuses the fake provider outside development.
- Facts: `Providers/Kyc/AGENTS.md:9-13`; `Services/Kyc/KycAmlLineage.cs`; `Services/Kyc/DiditScreeningSource.cs`; commerce spec O5.
- Links: `/privacy` §08.

### 14. Sign in with your community's node — GATED (first relying-party client registered and issuer address live)
- Persona: integrating-developer, community-member. Bridge: DV-2, CM-1.
- Thesis: An app can let people sign in with the identity their group already holds, and ask again before anything sensitive. The sign-in provider is on main, but no relying-party client is registered and its public address does not resolve yet.
- Facts: `Controllers/Oidc/OidcAccountControllers.cs`; `Services/Oidc/` (`OidcAuthorize.cs`, `OidcTokens.cs`, `OidcRegistration.cs`, `AGENTS.md`).
- Links: brief 4, `/workflows/consent-records`.

### 15. Mandates and limits: acting for a client without holding their keys — GATED (delegation built, or owner approves a labelled-plan post)
- Persona: managing-agency. Bridge: MA-1..MA-5.
- Thesis: An agent acting for a client needs a dated, revocable mandate with limits, and the client must see every action. This is the design AZOA is building; none of it is live.
- Facts: `conductor/tracks/managed-tenant-delegation_20261128/spec.md` D3-D6, D9, D10.
- Links: brief 4.

### 16. Card payments for small marketplaces: the plan — GATED (commerce Phase 0; counsel for ownership/royalty parts)
- Persona: tenant-owner. Bridge: FA-4, TR-2.
- Thesis: Splitting a card order between sellers, the shop and affiliates is mostly about who owns refunds and disputes. Publish only as a labelled roadmap.
- Facts: `conductor/tracks/marketplace-commerce_20261128/spec.md` §1, O10/O14/O17/O18; `plan.md` Phase 0 unchecked. No "available" wording; no fractional ownership claims.
- Links: `/architecture`.

## Series and order
- "Retry honestly": 1, 3, 2, 8, 6.
- "Who acts as you": 4, 5, then 14 and 15 when gates clear.
- "Honest status": 7, 10, 9, 11.
Ship 7 and 10 first if the fix lane has not yet corrected the registration and fiat copy, since they anchor every CTA.
