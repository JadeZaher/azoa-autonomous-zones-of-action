---
type: track-plan
track: member-rbac-approval-workflows_20261205
created: 2026-12-05
status: pending
---

# Plan — member RBAC and approval-gated workflows

Design: [spec.md](spec.md). Nothing starts until the owner answers §I. Tests are real flows through the HTTP seam
(`tests/` integration host), one sweep at the end of each phase.

## Phase 1 — drop the connector stopgap safely (M, ~1.5-2 weeks)

Smallest slice: engine-owned policy class, per-workflow run grants, single-approver member gate (node UI + authenticator).

Tasks
1. `Services/Actions/ActionStepPolicy.cs` (new): `auto`/`member` per `ActionNodeType` from `ActionNodeClassification` + explicit
   table; unclassified = `member`; never-pre-authorisable list. Architecture test: every enum value classified.
2. `Models/Actions/WorkflowAccessGrant.cs` + Surreal model/migration; `ActionManager.LoadStartableActionAsync`
   (`Managers/ActionManager.cs:166`) reads grants; migration writes `any-member` grants for existing `Open` published workflows and
   member grants for `InviteOnly` lists.
3. Member approval gate (single approver = runner): `Services/Actions/Workflow/MemberApprovalGate.cs`; step handler
   (`ActionNodeStepHandler.cs:193-207`) parks `member` steps of delegated-session runs with `MEMBER_ACTION_REQUIRED` + completion
   URL, binding the frozen input hash; approval through `ApprovalEnvelope` (device) or recent-login session; internal un-park.
4. Start confirmation for non-owned workflows from delegated sessions, binding `{workflowId, publishedVersionHash}`; optional
   remembered pre-authorisation per (member, workflow, hash).
5. Frontend: "Action required" page per parked step; authenticator `features/approvals` renders the node-generated summary.
6. Connector: remove the interim checks in favour of the engine policy (same observable behaviour).

Security properties to prove (flows)
- Assistant starts an owned workflow with only `auto` steps → completes, no prompt.
- Assistant hits a `member` step → run parks `MEMBER_ACTION_REQUIRED`; no connector tool completes it; member completes on node → run continues.
- Approval for step X with params p cannot admit X with params p' (edit/republish between) → parks again.
- Non-owned workflow started by assistant parks at start; republish after confirmation → `WorkflowChanged`.
- Non-granted member cannot start a non-public workflow (answers "not found").
- Never-pre-authorisable kind still prompts even with a pre-authorisation grant.

Must NOT change: owner-started first-party (non-delegated) runs; signing-scope admission for scoped steps; `LoadOwnedRunAsync`
privacy; step-up wire format.

## Phase 2 — RoleCheck + multi-party ApprovalGate (L, ~3 weeks)

Tasks
1. `member_role`, `member_role_assignment` (seeded roles mirroring `TenantRoles` and `AzoaDappRoles`, read-only), `IMemberAuthority`
   resolver; no-escalation + last-owner invariants as pure functions (`Services/MemberAuthority/MemberAuthorityInvariants.cs`),
   modelled on `Services/NodeAdmin/NodeAdminInvariants.cs`.
2. `ActionNodeType.RoleCheck`, `ActionNodeType.ApprovalGate`: config registry, output schema, classification (ReadOnly), handlers;
   approval-set rows, quorum, ordering, SoD, expiry, withdrawal; admission re-check of eligibility on bound nodes.
3. Step permissions for scope-less kinds (`step.*`), seeded to `tenant.member`/`dapp.user` for own resources.
4. Approver inbox (node UI) + authenticator multi-request list; rate caps on open requests.
5. DevKit/plugin skills + `docs/DAPP-DEVELOPER-GUIDE.md` authoring docs for the two nodes.

Flows to prove: 2-of-3 finance approvers release a transfer; requester's own approval does not count; approver removed from role
before admission → step parks; approvals expire → run fails/branches; quorum > eligible set refused at gate; approval from tenant A
cannot satisfy tenant B gate; assistant token cannot approve.

Must NOT change: existing tenant-role policy outcomes (`Program.cs:617`) and dapp-role checks — equivalence tests.

## Phase 3 — groups, admin UI, role-scoped execution (L, ~3-4 weeks)

Tasks: `member_group` + membership; role/group admin UI in tenant and dapp consoles; move legacy role checks onto the evaluator
behind equivalence tests; per-member authority revision for caching; `executeAs: approving-role` for scope-owned resources with the
fence checks in spec §C; audit views.

NFT-driven grants (spec §A.1), in this phase because they are a grant source for roles/groups:
1. Confirm freeze/clawback authority call sites; `role_asset_binding` model; binding create with double no-escalation check.
2. Holding evaluator over node wallet/asset records (custodial + external with proof ≤ 30 d; holds/escrow excluded), 60 s cache,
   forced fresh read on approval and admission; holding period; rail isolation via `RealValuePosture`.
3. Approval snapshots carry grant state; quorum re-evaluation on holder change.
Possible earlier slice: if the owner picks soulbound-only (decision 6), a soulbound-credential binding can ride Phase 2 cheaply
(no transfer semantics, revocation already exists).

Flows to prove (NFT): transferring the token moves the role and drops the old holder's unexecuted approval; token acquired after
the approval request cannot approve it; burned/revoked/frozen token stops granting before the bound step admits; Simulated-rail
token cannot satisfy a permission on an Economic step; binding by a member who could not assign the role is refused.

Flows to prove: group grant gives run to all members and revocation removes it mid-run for not-yet-admitted steps; `executeAs`
cannot touch a runner-personal resource or any never-delegable kind; non-escalating admin cannot create a role with permissions
they lack.

Must NOT change: node-admin RBAC (separate system); credential ceiling semantics.

## I. Open decisions for the owner

1. **Grandfather existing public workflows as "any member may run"?** Default: yes, as a visible, revocable grant. Alternative
   (owner-only) breaks every current non-owner user of a published workflow.
2. **Approval tier for `member` steps: session or device?** Default: device (authenticator) for Economic and custody kinds,
   recent-login session for the rest. All-device blocks members without an enrolled device.
3. **May a member pre-authorise a non-custody `member` step for an assistant per workflow hash?** Default: yes, except the
   never-list. No means the assistant pauses on every wallet-free write too, which defeats end-to-end driving.
4. **Is `Emit` `auto`?** Default: `auto` with a tenant `step.emit` permission (it hands settlement to the tenant, not funds). Making it
   `member` prompts on most commerce workflows.
5. **Who may define roles in a tenant?** Default: tenant `owner` only in Phase 2; delegable via `roles.manage` in Phase 3. Earlier
   delegation means building escalation UI sooner.
6. **NFT-granted roles that can approve: soulbound only, or transferable with a holding period?** Default: soulbound only for
   approval-bearing roles (transferable allowed for run/view roles). Transferable approval roles make roles tradable and need the
   full holding-period/snapshot machinery to resist borrow-and-approve.

Assumption (not asked): maximum approval expiry 7 days, gate default 2 days; reversible by configuration.
