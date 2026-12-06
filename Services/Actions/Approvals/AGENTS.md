---
type: doc
scope: Services/Actions/Approvals
---

# Services/Actions/Approvals — engine step policy, member approval gate, run grants

Track: `conductor/tracks/member-rbac-approval-workflows_20261205` (Phase 1). Owner decisions D1–D4 are in its `plan.md`.
The connector (`Services/McpConnector`) no longer owns any of this; it calls these primitives and keeps its tool results.

## §step-policy

`ActionStepPolicy` (`Services/Actions/ActionStepPolicy.cs`) is the one table: every `ActionNodeType` is `Auto` or `Member`
(unclassified = `Member`; `Every_step_kind_is_classified_explicitly` fails on a new kind). Tier and pre-authorisation are DERIVED
from facts, not a hand list (security review F1):

- `Device` tier when the kind may sign (`ActionSigningScopes.Required(kind, "")` is non-empty or unknown), moves value (Economic),
  changes custody or credentials (`CustodyKinds`), creates debt or deploys (`DebtAndDeployKinds`: LoanOpen, LoanRepaymentRecord,
  ActionGraphBundleDeploy), or is unclassified. `Session` otherwise.
- Never pre-authorisable (D3): every Device-tier kind plus governance (`GovernanceKinds`: a standing licence to vote is a membership
  decision). Pre-authorisable today: HolonUpdate/Delete/Interact/Propagate/Compose/Clone/MoveSubtree and ActionGraphBundleGenerate.
- Emit is `Auto` (D4; the tenant `step.emit` switch is Phase 2). Key/membership/role/consent/device/grant changes are not step kinds;
  a new kind in those categories goes into `CustodyKinds`.

## §credential-rule

`ActionStepPolicy.AppliesTo(run)` is THE seam: it reads the run's starting credential (`CredentialOf`: ConnectorGrant, ApiKey,
FirstPartySession) and gates the kinds in `ActionStepPolicy.Gated`. **Today `Gated = ConnectorGrant` only.**

Known gap, deliberately not closed in Phase 1 (owner decision pending): a run started by an API key, a DevKit key or a tenant child
token executes Member-class kinds with no member gate: wallet create/update/delete/set-default, LoanOpen, LoanRepaymentRecord,
governance, holon mutations and platform-runtime deploys (scope-less kinds pass `ActionNodeStepHandler` admission with no check;
signing kinds still need the scope on the key). Tenant backends and the event driver run these with API keys today, so widening the
gate would break them; the owner's decision becomes one line (`Gated |= GatedCredentials.ApiKey`) plus config.
`MemberApprovalFlowTests.Pinned_today_an_api_key_run_executes_member_steps_ungated` pins today's behaviour so a change is deliberate.
None of these credentials can complete a parked member step (FirstPartyLogin routes; `ActionSigningAuthorizationService`).

Gating is sticky: a fork copies the parent's credential witness (`ActionManager.ForkAsync`), and resume/retry reuse the same run.

## §hardening (security review of 07c4b25)

- Both tiers need a recent login on the approving session (`FreshLoginEvidence`, 15 min). A device added to an existing account
  cannot approve until `StepUp:NewDeviceApprovalDelay` (24 h) has passed, except one enrolled within `StepUp:OnboardingWindow`
  (30 min) of account creation; device enrolment and removal email the member (`StepUpDeviceService.NotifyAsync`).
- The authorisation runs FIRST and the device approval is consumed only after it lands; the decide CAS result is checked. A re-park
  never extends expiry past the original request plus 7 days.
- One stop path: `ActionManager.StopRunAsync`. A cancel that loses its CAS to an admitted step is reported
  (`RUN_STOPPED_AFTER_STEPS_RAN`, 200 with the step ids) instead of "nothing changed"; approvals are marked rejected only after the
  stop landed. Admission CASes on the run version, so a stopped run admits nothing.
- All author/user text goes through `Helpers/DisplayText.Clean` (control/bidi/zero-width stripped, 64 chars + …); the recipient and
  destination lead every transfer view.

## §gate

`Services/Actions/Workflow/MemberApprovalGate.cs`. `ActionNodeStepHandler` parks a `Member` step of a policy run
(`RecoveryState=NeedsMemberAction`, `MEMBER_ACTION_REQUIRED`, run `AwaitingReconciliation`) and the gate writes a `member_approval`
row whose id is `H(run|node|frozen input hash)` — the binding. The member's page (`GET api/approvals/runs/{id}`) is node-authored
by `MemberStepRenderer` from the handler's own typed config (§renderer); `Digest = H(run, step, kind, frozen hash, title, facts)`.
`ApproveAsync` re-renders, requires the same digest and an approvable step, then the tier's proof:

- `session`: `FreshLoginEvidence` — `auth_time` within `MemberApproval:RecentLoginWindow` (15 min) and the `auth_cut` watermark.
- `device`: a step-up approval (`azoa.workflow.step`, resource `workflow_step/<approval id>`) whose user, tenant, kind, resource and
  SHA3 digest re-derived from the CURRENT view (`StepUpGuard.TryDeriveDigest`) all match, `approved` and unexpired, then
  `approved -> consumed` by CAS. No device enrolled ⇒ `DEVICE_REQUIRED` with the enrol message; there is no weaker fallback.

Then `ActionSigningAuthorizationService.AuthorizeAsync(memberApproval: true)` records the consent and CASes the execution
(`signing_authority_json = NONE`): single use. At admission `StillHoldsAsync` re-renders; a changed view re-parks and
`ReopenApprovalAsync` puts the row back to pending. Expiry (`MemberApproval:Expiry`, default 2 d, clamped to 7 d) and an
authenticator rejection are applied lazily when the member's page or list is read: the row becomes `expired`/`rejected` and the run
fails. Every decision (`approved`, `rejected`, `expired`, `preauthorised`) is the row's single CAS transition with `decided_by`.
Deferred: a sweeper so an unread run fails exactly at expiry rather than at the next read.

## §renderer

`MemberStepRenderer` (moved from the connector): typed config through the handler's own parser, duplicate-key guard, every
reference resolved, `Coverage` per config type; `NotApprovableHere` for member kinds without a renderer ("undescribable ⇒ not
approvable"). Tests: `tests/AZOA.WebAPI.Tests/Actions/ActionStepPolicyTests.cs`.

## §start-confirmation

`WorkflowStartConfirmations`, called by `ActionManager.StartWorkflowRunAsync` for a non-owner start whose witness has an
`McpGrantId`: once (15 min, spent by the run) or standing (30 days, per member + workflow + published hash + grant, listed under
Connected AI tools, revocable). A republish changes the hash and asks again. Rows stay in `mcp_run_confirmation` (renaming the table
is deferred: it would need a migration for no behaviour change). Refusals carry `MEMBER_CONFIRMATION_REQUIRED` /
`MEMBER_CONFIRMATION_LIMIT`; the connector maps them to its unchanged tool result.

## §run-grants

`WorkflowAccessGrants` + `workflow_access_grant` (D1). **One authority**: the run-access fields (`run_access`, `invited_user_ids`,
plus published = public + Active). Grant rows are their visible projection with provenance (`grandfathered`, `invite`, `owner`)
and creation time, and they can only NARROW:

- `RunRefusalAsync` refuses whenever the fields refuse, even if a live row claims otherwise (logged as an inconsistency, fail
  closed), and additionally refuses a member whose row the owner explicitly revoked (`source = owner`).
- Every write path re-projects the rows in the same call (`ActionManager.SaveRunAccessAsync` → `SyncAsync`): update (public
  flag), publish, set run access, invite, remove invite, access-request approval, and the owner grants API. Rows the fields no
  longer support are revoked; any-member is live only while public + Active + Open. Unpublish needs no row write: the
  published check runs first and `ListAsync` re-syncs.
- The owner grants API (`PUT api/approvals/workflows/{id}/run-grants`) changes the FIELDS (any-member ⇔ Open/InviteOnly,
  member ⇔ invite list) and records `source = owner`; an explicit member revocation survives a later re-opening.
- `WorkflowRunGrantConsistencyTests` drives every control through HTTP and asserts after each that a live row means "may start"
  and a start never exceeds the fields.

`Migrations/20261206_090000__grandfather_workflow_run_grants.surql`: any-member only for public + Active + Open workflows;
member grants only for the invited users of InviteOnly workflows; nothing else (`INSERT IGNORE`, ids = `GrantId`). Revocation
stops new starts and forks; admitted runs continue (Managers/AGENTS.md §action-invitations). Start confirmations and D3
pre-authorisations are bound to the published hash, so a new version voids them, and a start is refused by the run-grant check
before any confirmation is consulted. Deferred: "owner-only by default for new publishes" (spec §B) — a publish-behaviour change.

## §options

`MemberApproval:Expiry` (2.00:00:00, max 7 d), `MemberApproval:RecentLoginWindow` (00:15:00),
`MemberApproval:PreauthorisationLifetime` (30.00:00:00).
