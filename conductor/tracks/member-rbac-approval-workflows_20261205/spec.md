---
type: track-spec
track: member-rbac-approval-workflows_20261205
created: 2026-12-05
status: pending
updated: 2026-12-05
related:
  - user-dapp-rbac
  - node-admin-rbac-cli_20261018
  - action-invitations-approval
  - managed-tenant-delegation_20261128
  - marketplace-commerce_20261128
---

# Member RBAC and approval-gated workflows (design)

Owner direction (2026-12-05): "We may need to support a RBAC member abstraction for granular permissions and permission groups
attached to various runs with role check nodes to allow for multi party approval gated workflows and execution scoped by role
access." Added the same day: "I do like a base set of guardrails for AI driven operation but it should be able to drive workflows
end to end, but yes things that are profile modification such as wallets and similar should prompt the user to complete the action
on the node."

**Goal.** An AI assistant (or any automation) can drive a workflow end to end, pausing only where a person's authority is genuinely
required; when it pauses, the right person (the member, or a quorum of role holders) completes it on the node, bound to exactly
what will execute. This track is a design; nothing here is implemented. Owner decisions D1-D6 (all defaults accepted 2026-12-05) are recorded in plan.md §Decisions.

Trigger: the public MCP connector security review (PR #70) found (a) any member can run a published workflow they can see but do
not own, (b) several step kinds need no signing scope, (c) the only confirmation of a write is the model passing `agreed: true`.
The connector ships an interim model today (§E); this design is its generalisation.

## 0. What exists today (ground truth at `0dda66ce`)

| # | Fact | Where |
|---|------|-------|
| 1 | A workflow is startable by its owner, or by anyone when `IsPublic && Active`; `RunAccess=InviteOnly` narrows that to owner + `InvitedUserIds`. No role/group dimension. | `Managers/ActionManager.cs:166-186`, `Models/Actions/ActionEnums.cs:176-182` |
| 2 | A non-owner must pass `ExpectedPublishedHash`; a mismatch is `WorkflowChanged`. The run stores `PublishedVersionHash`, `SourceActionId`, `OriginUserId` and a frozen definition snapshot. | `ActionManager.cs:1894-1919`, `:1936-1951` |
| 3 | A run acts for exactly one member (`run.UserId`, optional `ActingTenantId`); signal/advance/reconcile go through `LoadOwnedRunAsync`, which answers "not found" for any other member. | `ActionManager.cs:271-281`, `:2013` |
| 4 | Per step, `ResolveSigningScopes` decides admission: `null` parks; non-empty selects a signing grant from the run's original credential witness (non-owner credentials must hold every scope); **empty list admits with no check**. | `Services/Actions/Workflow/ActionNodeStepHandler.cs:193-207`, `Services/Signing/SigningAdmissionAuthorityFactory.cs:141-147` |
| 5 | The empty-scope list includes WalletCreate/Delete/SetDefault, HolonDelete/MoveSubtree, GovernanceVote, LoanOpen, Emit. | `Helpers/ActionSigningScopes.cs:22-33` |
| 6 | The engine already parks a step "for the participant" (`RecoveryState=NeedsParticipantAuthorization`, run `AwaitingReconciliation`, key `participant:{nodeId}`), and gated nodes park `AwaitingSignal` until `SignalAsync` un-parks single-winner. | `ActionNodeStepHandler.cs:344-352`, `:133-136`; `ActionManager.cs:2034-2046` |
| 7 | Every node kind already has an effect class: `ReadOnly`, `Economic`, `AccountAffecting` (with `Unclassified` = change). | `Services/Actions/ActionNodeClassification.cs:8-16,38-97` |
| 8 | Authority concepts are disjoint: one `User.DappRole` string (`dapp:user/developer/manager`), checked ad hoc (e.g. `Controllers/CredentialController.cs:63`); tenant roles `owner/finance_approver/member` (`Core/TenantRoles.cs:9-13`, policy `Program.cs:617`); node-admin permission strings + built-in roles with the no-escalation invariant (`Core/NodeAdminPermissions.cs:6-67`, `Services/NodeAdmin/NodeAdminInvariants.cs:10-20`); API-key scopes (`Core/AzoaScopes.cs:296-334`). |
| 9 | Step-up is a single-device, single-approver primitive: `AZOA-APPROVE-v1` envelope with a SHA3-256 digest of the canonical detail, node-stored canonical bytes, `approved -> consumed` CAS, enforced only for actions listed in `StepUp:RequiredActions` (empty by default). | `Services/StepUp/ApprovalEnvelope.cs:14-40`, `Services/StepUp/AGENTS.md:17-29`, `appsettings.json:78-81`, `Controllers/StepUp/StepUpApprovalsController.cs:50-76` |
| 10 | The connector token (`mcp_access`) is admitted as a non-owner witness: runs it starts need every node scope explicitly. | `Services/McpConnector/AGENTS.md` §tokens (branch `feat/public-mcp-connector`) |

**Missing** (verified by search): no member-level permission or group below tenant roles; no per-workflow grant beyond the
invite list; no N-of-M approval primitive (governance has quorum for proposals, `ConsumerGovernanceService.Finalization.cs:30`, but
not for gating a step); no node kind that checks a role or waits for approvals by people other than the runner.

## A. The RBAC model

**Principals in scope.** *Member* (a `user` row; the subject of every grant and approval). *Tenant* (a scope, and an owner of
roles; tenant roles become seeded roles). *Dapp* (a scope). *Connector grant / API key* (not a principal: a *ceiling* on what a
member's delegated session may do; it never holds roles). *Node admin* stays in its own RBAC (`NodeAdminPermissions`) and is out of
scope; node admins get no implicit member permissions.

**Permission vocabulary.** `<domain>.<verb>[.<qualifier>]`, the same grammar as node-admin permissions, e.g. `workflow.run`,
`workflow.signal`, `workflow.fork`, `workflow.publish`, `workflow.approve`, `step.wallet.delete`, `step.governance.vote`. Step
permissions are generated from `ActionNodeType` + its classification (one per non-ReadOnly kind), so the catalogue cannot drift
from the engine. **Relation to API-key scopes:** scopes remain the *credential ceiling* (what this token may ask for); permissions
are *member authority* (what this member may do in this scope). Effective authority = permission ∩ credential ceiling. A
per-kind map `StepPermission -> required scope` lives next to `ActionSigningScopes`, so there is one table, not two systems.

**Roles and groups.** A *role* is a named set of permissions owned by a scope (tenant or dapp; node-wide built-ins are read-only
seeds). A *group* is a named set of members owned by a scope. Assignments are `(subject: member|group, role, scope)`.
Groups exist so a publisher grants "run" to "Finance team" once, not member by member.

**Scope of an assignment.** `node` (built-ins only) ⊃ `tenant:{id}` ⊃ `dapp:{id}` ⊃ `workflow:{id}`. Evaluation is the union of
assignments whose scope contains the target. A *run* is not an assignment scope; a run inherits from its workflow, and approvals
(§C) attach to runs.

**Who defines and assigns.** Holders of `roles.manage` in the scope. **No-escalation** (modelled on
`NodeAdminInvariants.Escalates`, `:13`): an actor may create, edit or assign a role only if every permission in it is already in
the actor's effective set in that scope; the last holder of the scope owner role cannot be removed (`BreaksLastOwner`, `:20`).
Self-assignment is refused outright (it could never add authority and only muddies audit).

**Mapping existing roles without behaviour change.** Seeded, read-only roles: `tenant.owner`, `tenant.finance_approver`,
`tenant.member` mirror `TenantRoles`; `dapp.user/developer/manager` mirror `User.DappRole`. Existing checks (`Program.cs:617`,
`CredentialController.cs:63`) keep reading the old fields in Phase 1-2; Phase 3 moves them onto the evaluator behind an equivalence
test. Nothing that passes today fails, nothing that fails today passes.

**Storage (SurrealDB, `Persistence/SurrealDb/CONVENTION.md`).** `member_role {scope, name, permissions[], builtin, revision}`,
`member_group {scope, name}`, `member_group_member {group, member}`, `member_role_assignment {subject, role, scope, granted_by,
granted_at, revoked_at}`, `workflow_access_grant {action, subject, permissions[], granted_by, ...}`. Unique indexes on natural keys;
all writes CAS on `revision`.

**Evaluation and caching.** One `IMemberAuthority.EvaluateAsync(member, permission, scope)` resolver (the pattern of the
managed-tenant `ManagerGrant` resolver). Per-request memo only; no cross-request cache in Phase 1-2 (the sets are small, an indexed
read is cheaper than invalidation bugs). Phase 3 adds a per-member authority revision counter to cache safely.

### A.1 Grant sources: direct assignment and NFT-driven grants

Owner (2026-12-05): "For the RBAC it may be nice to allow for NFT driven role grants." A `member_role_assignment` has a
**source**: `direct` (above) or `asset` (a `role_asset_binding`). Both feed the same evaluator; nothing downstream knows which.

What exists to build on: NFT lifecycle with mint/transfer/burn/revoke stages (`Controllers/NftController.cs`,
`Helpers/NftLifecycleIntentFactory.cs:14-43`); soulbound tokens are a metadata flag (`IsSoulbound`) whose create/deliver/revoke
stages are platform-authorised and whose signing grant must have issuer = actor (`Helpers/NftTransactionAuthorization.cs:27-28`);
credential revocation by `credential:revoke:sign` (`Controllers/CredentialController.cs:95`,
`Services/Actions/Handlers/CredentialRevokeNodeHandler.cs`); external-wallet ownership by a signed challenge, 5-minute lifetime
(`Managers/WalletAuthManager.cs:21,61`); the single real-value evaluator that the simulated rail also reads
(`Services/Posture/RealValuePosture.cs:17-40`, `Managers/WalletManager.cs:561`). Freeze/clawback authority held by the platform
reserve is per the brief; its exact call sites were not traced for this design and must be confirmed in Phase 3 task 1.

1. **Binding.** `role_asset_binding {scope, role, chain, rail, match: asset_id | collection | fungible_threshold, attribute?,
   soulbound_required, min_holding_period, created_by, revision}`. Creating a binding needs `roles.manage` in the scope **and** the
   no-escalation rule applied twice: the creator must hold every permission in the role, and the *issuer authority* of the asset
   (who can mint into the collection, or the credential issuer) becomes a role-granting authority, so binding is refused unless the
   issuer is the scope itself (tenant/dapp-controlled issuer key) or a member who could assign the role directly. A later change of
   issuer/mint authority suspends the binding until re-confirmed.
2. **Evaluation.** Against the node's own wallet/asset records, refreshed by the existing chain indexer, not a live chain call per
   check. "Holding" = the asset sits in the member's custodial wallet, or in an external wallet with an ownership proof younger
   than 30 days (re-proved by the signed challenge); units under a hold, in escrow, listed or lent do not count. Snapshot is cached
   per member with a staleness window of 60 s for ordinary permissions; **any approval or bound-step admission forces a fresh read**
   of the node's records (one indexed query), plus `min_holding_period` (default 24 h for approval-bearing roles).
3. **Transfer.** The role moves with the token. In-flight runs: no effect on steps already admitted; later steps re-evaluate at
   admission. Approvals record approver identity **and** the grant snapshot (binding id, asset, holding-since); at bound-step
   admission each approval is re-checked, and an approval whose approver no longer holds the grant is dropped and quorum
   re-evaluated (the gate re-parks if short). Borrow-approve-return (flash/loan) is closed by: holding period ≥ 24 h before the
   grant counts for approvals, snapshot taken at approval-request time (a holder acquired after the request cannot approve it),
   re-check at execution, and `soulbound_required` for sensitive roles.
4. **Revocation.** Burn, credential revoke, clawback and freeze all end the grant; a frozen asset is not "held". Effect: next
   indexer refresh (seconds) for evaluation, and immediately for approvals because admission forces a fresh read. A binding can
   also be revoked directly by the scope.
5. **Rail isolation.** A binding's rail must equal the posture of the action it gates: an asset on the Simulated rail or any
   non-real-value network can grant roles only while `RealValuePosture.Evaluate` reports `simulated`/`test-network`, and can
   **never** satisfy a permission on an Economic step, a real-value route, or a cross-rail action. Checked in the evaluator from the
   same posture evaluator the simulated rail uses, not from a per-binding flag.
6. **Privacy.** Holding is public on-chain, so a bound role is public too. Bindings are opt-in per role and flagged "public
   membership" in the admin UI; the node maps wallets to members off-chain only (no member id in token metadata), and pairwise
   subject identifiers stay as today for relying parties.
7. **Never NFT-granted.** Node-admin roles (separate system), custody, key export/rotation, role/grant administration
   (`roles.manage`), and everything on the never-pre-authorisable list (§D). Approval-bearing roles require soulbound tokens by
   by owner decision D6; transferable tokens grant run/view roles only.

**Audit.** Every role/group/assignment/grant write and every approval decision appends to the existing audit stream with actor,
before/after and scope.

## B. Workflow access control

| Act | Rule |
|-----|------|
| view | owner, or `IsPublic && Active` (unchanged, `ActionManager.cs:154-155`), or `workflow.view` grant |
| run | owner, or `workflow.run` on the workflow (direct grant, group, or role in a containing scope). `IsPublic` alone **no longer implies run** for new workflows (§B migration). |
| signal / advance | the run's member (today), plus holders of `workflow.signal` on that run's workflow **only for gates whose config names them** |
| fork | `workflow.fork` (default: same as run, as today `:1004`) |
| publish / grant | owner, or `workflow.publish` in the dapp/tenant scope; granting is subject to no-escalation |

**A run's authority (confused deputy).** A run always acts for the *runner* (`run.UserId`), with the runner's credential ceiling
— never the publisher's. The publisher contributes *structure* (pinned by hash), not authority. This is how it works today (fact 4)
and the design keeps it: a non-owner running a published workflow cannot make it touch the publisher's wallets, and a publisher
cannot make a runner's step act with publisher rights. The only way authority other than the runner's enters a run is an approval
(§C) or a scoped execution grant (§C "execution scoped by role"), both explicit, bound and audited.

**Visibility of runs.** Runs stay private to the runner (fact 3). Approvers see only the approval request (what they are asked to
sign) plus a redacted run header (workflow name, hash, step, requester) — not the run's other outputs.

**Migration.** Existing published `Open` workflows are **grandfathered as `run: public`** (an explicit `workflow_access_grant`
to the pseudo-subject `any-member`, written by a one-shot migration and visible/revocable by the owner). `InviteOnly` invite lists
become direct `workflow.run` grants. New publishes default to owner-only unless the publisher adds a grant. Assistant-started runs
of a non-owned workflow always take the start confirmation (§E) regardless of grants.

## C. New node kinds

### `RoleCheck`
Config: `{ permission | role, scope: "tenant"|"dapp"|"workflow", subject: "runner" | "approvers-of:<gateId>", onFail: "fail"|"branch" }`.
Evaluates `IMemberAuthority` for the subject at fire time (not at start — roles can change mid-run). `ReadOnly` classification;
outputs `{ allowed: bool }`. `onFail=fail` fails the run with a non-retryable `ROLE_REQUIRED`; `onFail=branch` routes via the
existing `Condition` edge machinery. A RoleCheck is advisory for flow; it is **not** what makes a later step safe — every guarded
step re-checks at admission (below), so deleting a RoleCheck from a fork cannot widen authority.

### `ApprovalGate`
Config:
```json
{ "approvers": { "roles": ["tenant.finance_approver"], "groups": [], "members": [], "includeRunner": false },
  "quorum": 2, "ordered": false, "excludeRequester": true, "distinctFrom": ["<otherGateId>"],
  "expiresIn": "P2D", "onExpire": "fail" | "branch", "binds": ["<nodeId>", "..."] }
```
- **Who approves:** the union of the listed subjects, resolved at *decision time* (a removed role holder can no longer approve).
- **Quorum N-of-M**, optional strict ordering; **separation of duties**: `excludeRequester` (default true when anyone other than the
  runner can approve), `distinctFrom` (no member approves two gates of the same run). The node refuses a config where the eligible
  set at gate time is smaller than the quorum (fails fast, instead of parking forever).
- **What is signed:** an `AZOA-APPROVE-v1` envelope (reusing `ApprovalEnvelope.Build`) whose detail is
  `{ runId, gateId, workflowId, publishedVersionHash, boundNodes: [{ nodeId, nodeType, frozenInputHash }], requester, expiresAt }`.
  `frozenInputHash` is the same `CanonicalJson.HashCanonical(canonical)` the step handler already computes (`ActionNodeStepHandler.cs:184-189,201`).
  The approval therefore cannot be replayed onto another run, step, parameter set or workflow revision.
- **Human-readable summary** is generated by the node from the frozen inputs and `ActionNodeClassification` (effect + subject:
  "Delete wallet entry 0xab..cd"), never from text the workflow author or an assistant supplies — closes blind-signing/phishing.
- **Delivery:** node web UI (session + recent login) and the authenticator app via step-up device keys (existing
  `/api/stepup/devices/{id}/approvals` list and `/decision` routes). Tier per gate: `session` or `device` (default `device` for
  Economic and custody kinds).
- **Revocation:** an approver may withdraw before quorum; after quorum the gate is closed and the bound steps are admitted.
- **Expiry:** `onExpire=fail` (default) fails the run; `branch` follows an expiry edge. Expired approvals are never counted.
- **Parking/resume:** the gate parks with the existing gated-node path (`AwaitingSignal`, key = gateId). Approvals are stored as
  rows; when quorum is reached the node itself calls the internal un-park (`TrySignalAsync`) with payload `{ approvalSetDigest }`.
  Approvers never call `SignalAsync`; signals cannot satisfy a gate.
- **Admission check (the load-bearing one):** when a *bound* node is admitted, the step handler recomputes its `frozenInputHash`
  and requires a closed approval set covering it with every approval unexpired and each approver still eligible. Mismatch parks
  for participant authorization. This is what makes hash pinning and "stale approval" safe.
- **Audit:** request, each decision (device id, signature suite), withdrawal, quorum, consumption.

### Execution scoped by role
A gate may declare `executeAs: "approving-role"` for bound steps whose subject is a *scope* resource (tenant treasury, dapp
config), never the runner's personal resources. The signing fence then selects a grant from the **approvers' tenant role**, not the
runner's credential, and must check: the bound step's frozen hash equals the approved one; the scope of the resource equals the
role's scope; quorum approvers still hold the role at admission; the step kind is not on the never-delegable list (§D). Phase 3
only; until then all steps execute as the runner.

### Diagram — approval-gated run

```mermaid
sequenceDiagram
    participant A as Assistant (mcp_access)
    participant N as AZOA node engine
    participant M as Runner (member)
    participant P as Approvers (role holders)
    A->>N: start workflow W @ hash H (not owned)
    N-->>M: START parked: confirm W@H (MEMBER_ACTION_REQUIRED, URL)
    M->>N: confirm on node (session / device)
    N->>N: auto steps run as runner
    N->>N: ApprovalGate G parks (AwaitingSignal), binds node X with frozenInputHash h
    N-->>P: AZOA-APPROVE-v1 {runId, G, W, H, X:h, expiry}
    P->>N: device-signed approvals (2 of 3, requester excluded)
    N->>N: quorum reached -> internal un-park
    N->>N: admit X: recompute h, check approvals live + eligible
    N-->>A: run continues / completes (assistant only reads status)
```

## D. Step-kind policy (the default that grants refine)

Every node kind gets a **policy class**, derived from `ActionNodeClassification` plus an explicit table:

| Class | Meaning | Kinds |
|-------|---------|-------|
| `auto` | runs without a person when the credential ceiling allows | ReadOnly kinds (Get/Query/Search/Condition/ComposeOutputs/GateCheck/Tally/Balance), HolonCreate/Update/Clone/Compose/Propagate/Interact, Emit (*ReadOnly today, `ActionNodeClassification.cs:82`; it hands settlement to the tenant — keep `auto` but require `step.emit` permission on the tenant, owner decision D4*) |
| `member` | needs the acting member's own completion on the node | anything needing a signing scope (fact 4 non-empty list), plus WalletCreate/Update/Delete/SetDefault, GovernanceVote, GovernanceProposalCreate, LoanOpen, LoanRepaymentRecord, HolonDelete, HolonMoveSubtree, BlockchainExecute, ActionGraphBundleDeploy, and anything changing keys, custody, credentials, memberships, consents or funds |
| default | **unclassified = `member`** | new kinds fail safe until classified |

Scope-less kinds get explicit permissions (`step.wallet.delete`, `step.governance.vote`, `step.loan.open`, `step.holon.delete`,
`step.holon.move`, `step.emit`); `tenant.member` and `dapp.user` seed them for the member's *own* resources so today's
owner-run workflows keep working.

**Grants can refine the default** in two directions: a `workflow_access_grant` may (1) *pre-authorise* a specific `member` step
kind for a specific workflow hash for runs started by a delegated session (the member approves once at grant time, bound to the
hash; a new hash voids it), or (2) *require more*: raise a step to an N-of-M ApprovalGate.

**Never pre-authorisable for an AI-driven run** (always a live member completion, `device` tier): key export or rotation,
custody changes (wallet create/delete/set-default, recovery, guardian set), credential issue/revoke, membership/role/consent
changes, adding/removing step-up devices, granting workflow access, and any Economic step above a member-set cap. The same list
can never be the subject of `executeAs`.

## E. Replacing the connector interim model

| Interim rule (connector, 2026-12-05) | General rule here |
|---|---|
| (1) step kinds classed `auto`/`member`; unclassified = `member` | §D policy class, same table, owned by the engine not the connector |
| (2) `member` step in an assistant-started run parks `MEMBER_ACTION_REQUIRED` with a completion URL; the assistant has no tool to complete it | A **single-approver ApprovalGate** auto-inserted before each `member` step: approvers = `{runner}`, quorum 1, channel node UI or authenticator, binds the step's frozen hash. The assistant has no approve tool; `SignalAsync` cannot satisfy it. |
| (3) non-owned workflow may run, but START parks for one-time confirmation bound to workflow id + hash; owned start immediately | A single-approver gate on the run's **start**, binding `{workflowId, publishedVersionHash}` (extends today's `ExpectedPublishedHash`, fact 2, from "the model passed a hash" to "the member signed the hash"). With Phase 1 run grants, the member's prior approval of that hash may be remembered per workflow (pre-authorisation, §D) so repeat runs start immediately. |
| (4) signals/reads limited to own runs | `LoadOwnedRunAsync` unchanged for delegated sessions; role-based signal rights (§B) are never available to `mcp_access` |

So an assistant drives `auto` steps end to end and stops only at member steps and start-of-foreign-workflow; it can never be one of
the approvers in a multi-party gate (approvals require a first-party session or device, and the connector token is neither).

## F. Threats

| Threat | Handling |
|---|---|
| Escalation via role assignment | no-escalation invariant on create/edit/assign; last-owner rule; roles scoped, built-ins read-only; audit |
| Approval phishing / blind signing | node-generated summary from frozen inputs + classification; author/assistant text shown only as clearly labelled "note"; device tier for consequential kinds |
| Replay | envelope binds runId, gateId, workflow hash, bound frozen hashes, expiry; `approved -> consumed` CAS (existing step-up semantics) |
| Collusion / quorum sizing | `excludeRequester`, `distinctFrom`, refuse quorum > eligible set, owner-visible warning when quorum = eligible set (no slack) or quorum 1 on Economic |
| Stale approvals after role removal | eligibility re-checked at admission of bound steps, not only at decision |
| DoS by never approving | mandatory `expiresIn` (max set per node), `onExpire` path, runner may cancel |
| Publisher changes workflow between approval and run | run frozen at start (`ActionRunSnapshot`); approvals bind frozen input hashes; a republish changes the hash and voids start confirmations and pre-authorisations |
| Tenant isolation | every assignment scoped; evaluator never unions across tenants; approver lists resolve inside the run's `ActingTenantId` |
| NFT borrow/flash-approve, mint-to-grant | holding period, request-time snapshot, execution re-check, soulbound for approval roles; binding refused unless issuer could assign the role (§A.1) |
| Simulated NFT unlocking real value | rail isolation from `RealValuePosture` (§A.1-5) |
| Prompt-injected assistant spamming approvals | per-member cap on open approval requests and per-grant rate (reuse `RequestsPerMinute` budget); collapsed duplicate requests (same digest); one-tap "disconnect assistant" revokes the grant (`mcp_grant` revocation) |

## G. Options

1. **Permission source.** (a) *New member-permission system with scopes as a ceiling* — clean separation, one more table set.
   (b) *Extend API-key scopes into member roles* — fewer concepts, but scopes are per credential and self-issuable
   (`AzoaScopes.cs:296`), so members would grant themselves authority. **Recommend (a)** with the single kind→scope map.
2. **Approval primitive.** (a) *Build ApprovalGate on StepUp* (envelope, device keys, CAS, authenticator UI) adding an approval-set
   row for quorum. (b) *New primitive*. **Recommend (a)**: the crypto and app already exist; only the multi-approver aggregate and
   gate binding are new.
3. **Assignment granularity.** (a) tenant/dapp/workflow scopes (above). (b) also per-run assignments. **Recommend (a)**; per-run
   needs are met by ApprovalGate member lists, avoiding a run-scoped role table that never gets cleaned up.

## I. Decisions

Recorded in [plan.md §Decisions](plan.md#decisions-owner-2026-12-05): D1-D6 accepted 2026-12-05.
