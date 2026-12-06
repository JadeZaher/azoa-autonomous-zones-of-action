---
type: track-plan
track: member-rbac-approval-workflows_20261205
created: 2026-12-05
updated: 2026-12-06
status: in-progress
---

# Plan — member RBAC and approval-gated workflows

Design: [spec.md](spec.md). Owner decisions are recorded below (all six defaults accepted 2026-12-05). Tests are real flows
through the HTTP seam (`tests/` integration host), one sweep at the end of each phase.

## Sequencing

Phase 1 starts **after PR #70 (public MCP connector) merges**: Phase 1 moves the connector's interim `auto`/`member`
classification, member-completion parking (`MEMBER_ACTION_REQUIRED`) and start confirmation into the engine, then removes the
interim checks from the connector. PR #70 is still open at the time of writing, so the files to supersede are provisional (from the
PR diff); re-verify on main when it merges:
- `Mcp/Tools/AzoaConnectorTools.cs` (interim run-start / member-step checks), `Mcp/ToolCallContext.cs`, `Mcp/McpToolBridge.cs`
- `tests/AZOA.WebAPI.IntegrationTests/McpConnector/McpConnectorFlowTests.cs`,
  `tests/AZOA.WebAPI.IntegrationTests/Mcp/McpAuthScopingIntegrationTests.cs`,
  `tests/AZOA.WebAPI.IntegrationTests/Mcp/McpInjectionSuiteTests.cs` (interim-rule assertions move to engine flow tests; the
  observable connector behaviour must stay the same)

## Phase 1 — engine-owned member gate; drop the connector stopgap (M, ~1.5-2 weeks)

Status 2026-12-06: implemented on `feat/rbac-phase1` (PR open, awaiting independent security review). Per-task status below; design notes in `Services/Actions/Approvals/AGENTS.md`; app contract in [authenticator-approval-contract.md](authenticator-approval-contract.md).

Tasks
1. [x] `Services/Actions/ActionStepPolicy.cs` (new): `auto`/`member` per `ActionNodeType` from `ActionNodeClassification` + explicit
   table; unclassified = `member`; Emit = `auto` (D4); never-pre-authorisable list. Architecture test: every enum value classified.
2. [x] `Persistence/SurrealDb/Models/MemberApprovals.cs` (was `Models/Actions/WorkflowAccessGrant.cs`) + Surreal model/migration; `ActionManager.LoadStartableActionAsync`
   (`Managers/ActionManager.cs:166`) reads grants; migration writes a visible, revocable `any-member` run grant for every existing
   `Open` published workflow (D1) and member grants for `InviteOnly` lists.
3. [x] Member approval gate (single approver = runner): `Services/Actions/Workflow/MemberApprovalGate.cs`; step handler
   (`ActionNodeStepHandler.cs:193-207`) parks `member` steps of delegated-session runs with `MEMBER_ACTION_REQUIRED` + completion
   URL, binding the frozen input hash. Tier (D2): authenticator device (`ApprovalEnvelope`) for Economic and custody kinds,
   recent-login session for the rest; internal un-park.
4. [x] Start confirmation for non-owned workflows from delegated sessions, binding `{workflowId, publishedVersionHash}`; per-hash
   pre-authorisation of non-custody `member` steps for an assistant, never-list excluded (D3).
5. [~] Frontend "Action required" page (done: list, run detail with device flow, redirects from `/runs/*`, pre-authorisations under Connected AI tools); owner run-grant UI CUT (API only: `api/approvals/workflows/{id}/run-grants`); authenticator app side is a separate lane (contract written).
6. [x] Connector: remove the interim checks listed under Sequencing (same observable behaviour).

Security properties to prove (flows)
- Assistant starts an owned workflow with only `auto` steps (incl. Emit) → completes, no prompt.
- Assistant hits a `member` step → parks `MEMBER_ACTION_REQUIRED`; no connector tool completes it; member completes on node → continues.
- Economic/custody step cannot be completed with a session alone; needs the device approval.
- Approval for step X with params p cannot admit X with params p' → parks again.
- Non-owned workflow started by assistant parks at start; republish after confirmation → `WorkflowChanged`.
- Grandfathered public workflow still runnable by a non-owner; owner revokes the grant → "not found".
- Never-list kind still prompts despite a pre-authorisation.

Must NOT change: owner-started first-party runs; signing-scope admission; `LoadOwnedRunAsync` privacy; step-up wire format.

## Phase 2 — roles, RoleCheck, multi-party ApprovalGate, soulbound-credential bindings (L, ~3.5 weeks)

Tasks
1. `member_role`, `member_role_assignment` (seeded read-only roles mirroring `TenantRoles` and `AzoaDappRoles`), `IMemberAuthority`
   resolver; no-escalation + last-owner invariants (`Services/MemberAuthority/MemberAuthorityInvariants.cs`, modelled on
   `Services/NodeAdmin/NodeAdminInvariants.cs`). Only the tenant owner defines roles in a tenant (D5).
2. `ActionNodeType.RoleCheck`, `ActionNodeType.ApprovalGate`: config registry, output schema, classification, handlers; approval
   sets, quorum, ordering, SoD, expiry (max 7 d, default 2 d), withdrawal; admission re-check of eligibility on bound nodes.
3. `step.*` permissions for scope-less kinds (incl. tenant `step.emit` switch-off), seeded for own resources.
4. Soulbound-credential role binding (D6): `role_asset_binding` limited to `soulbound_required = true` credential tokens; binding
   create with the double no-escalation check (spec §A.1-1); holding = present and not revoked in the node's records; revocation via
   existing credential revoke. These bindings may carry approval-bearing roles.
5. Approver inbox (node UI) + authenticator multi-request list; rate caps on open requests.
6. DevKit/plugin skills + `docs/DAPP-DEVELOPER-GUIDE.md` authoring docs.

Flows to prove: 2-of-3 finance approvers release a transfer; requester's approval does not count; approver removed from role
before admission → step parks; approvals expire → fail/branch; quorum > eligible set refused; tenant A approval cannot satisfy a
tenant B gate; assistant token cannot approve; non-owner member cannot define a tenant role; soulbound credential grants an approver
role and revoking it before admission drops that approval and re-parks the gate; a transferable token cannot be bound to an
approval-bearing role; a simulated-rail credential cannot satisfy a permission on an Economic step.

Must NOT change: existing tenant-role policy outcomes (`Program.cs:617`) and dapp-role checks (equivalence tests).

## Phase 3 — groups, admin UI, transferable-token grants, role-scoped execution (L, ~3.5 weeks)

Tasks
1. `member_group` + membership; role/group admin UI in tenant and dapp consoles; `roles.manage` delegable (D5).
2. Move legacy role checks onto the evaluator behind equivalence tests; per-member authority revision for caching.
3. Transferable-token grants for run/view roles only (D6): confirm freeze/clawback authority call sites; collection and fungible
   threshold matches; holding evaluator (custodial + external with proof ≤ 30 d; holds/escrow/listed excluded), 60 s cache, forced
   fresh read on admission, holding period, request-time snapshots; rail isolation via `RealValuePosture`.
4. `executeAs: approving-role` for scope-owned resources with the fence checks in spec §C; audit views.

Flows to prove: group grant gives run to all members and revocation affects not-yet-admitted steps; `executeAs` cannot touch a
runner-personal resource or a never-delegable kind; non-escalating admin cannot create a role with permissions they lack; token
transfer moves a run grant; a token acquired after a run request does not count; burned/frozen token stops granting.

Must NOT change: node-admin RBAC; credential ceiling semantics.

## Decisions (owner, 2026-12-05)

All six recommended defaults accepted.
- **D1** Existing public workflows are grandfathered as a visible, revocable "any member may run" grant.
- **D2** Approval tier for `member` steps: authenticator device for Economic and custody steps; recent-login session for the rest.
- **D3** A member may pre-authorise non-custody `member` steps for an assistant per workflow hash, except the never-list.
- **D4** Emit is `auto`, with a tenant `step.emit` permission to switch it off.
- **D5** Roles in a tenant are defined by the tenant owner only in Phase 2; delegable via `roles.manage` in Phase 3.
- **D6** NFT-granted roles that can approve require a soulbound token; transferable tokens are allowed for run/view roles only.
  Consequence: soulbound-credential bindings move to Phase 2; transferable-token grants stay in Phase 3.

Assumption (configurable): maximum approval expiry 7 days, gate default 2 days.
