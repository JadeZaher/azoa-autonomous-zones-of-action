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
- GovernanceProposalCreate and GovernanceTally are Device tier (`ElectionPublicationKinds`): they publish to an electorate of up to 100,000
  (`ConsumerGovernanceService.cs:51-80`) and a recorded tally is final (`Finalization.cs:21,33`). GovernanceVote stays Session: a vote can be
  changed while voting is open, because `SurrealGovernanceStore.Voting.cs` upserts the same person claim and only refuses a different voter or proposal.
- Pre-authorisable (D3) only through the explicit allow-list `PreAuthorisableKinds` (HolonUpdate/Delete/Interact/Propagate/Compose/
  Clone/MoveSubtree, ActionGraphBundleGenerate) AND the derived rules (Member, Session tier, not governance). A new kind is not
  pre-authorisable until added; an unlisted kind is Member + Device (`Only_allow_listed_kinds_are_pre_authorisable_and_unlisted_kinds_fail_safe`).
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

Owner note (accepted gap): an Auto read step feeding `Emit` hands member data to the tenant, which can then start an ungated
API-key run. That is the API-key gap above, reached from a connector run.

Gating is sticky: a fork copies the parent's credential witness (`ActionManager.ForkAsync`), and resume/retry reuse the same run.

## §hardening (security review of 07c4b25)

- Both tiers need a recent login on the approving session (`FreshLoginEvidence`, 15 min). A device added to an existing account
  cannot approve until `StepUp:NewDeviceApprovalDelay` (24 h) has passed, except one enrolled within `StepUp:OnboardingWindow`
  (30 min) of account creation; device enrolment and removal email the member (`StepUpDeviceService.NotifyAsync`).
- The authorisation runs FIRST and the device approval is consumed only after it lands; the decide CAS result is checked. A re-park
  never extends expiry past the original request plus 7 days.
- One stop path: `ActionManager.StopRunAsync`, for every non-terminal state. It CASes the RUN to Failed first (admission requires
  status Running at the scheduler version, so nothing new is admitted), then cancels only steps that never started, then re-reads
  once: any step running, finished or admitted is reported by kind and name (`RUN_STOPPED_AFTER_STEPS_RAN`, 200). 204 means no step
  ran. A finished run is `RUN_ALREADY_ENDED`; a run that kept changing is `RUN_CHANGED` (reload). Approvals are marked rejected only
  after the stop landed.
- `Helpers/DisplayText.Clean` strips control, format (bidi/zero-width), separators, private-use, unassigned and invisible fillers,
  caps combining marks and truncates by rune. Page-level names (workflow, step, publisher, pre-authorisation) are cleaned where the
  view models are built. The renderer FAILS CLOSED: if its title or any fact needs cleaning (a raw address, token id or symbol
  with control/bidi/newline characters), the step is Undescribable, so nothing unclean is ever device-signed. The recipient and
  destination lead every transfer view.
- New-device delay: `StepUp:NewDeviceApprovalDelay` ≥ 1 h and `StepUp:OnboardingWindow` ≤ 1 h are validated at start outside
  Development/Test. The onboarding exemption applies only to a self-registered account: no `owner_tenant_id`, no
  `external_user_id`, and no `member_handoff` targeting it. Every device add/remove writes `step_up_device_audit` with the
  notification outcome (sent, failed, no_address, mail_disabled).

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

`MemberStepRenderer` (moved from the connector; partial files `.Records.cs`, `.Assets.cs`): typed config through the handler's own parser,
duplicate-key guard, every reference resolved, `Coverage` per config type. The frozen (binding-resolved) config is what is parsed, never the
template, so an upstream-fed value is the value the approval is bound to. Rules every renderer follows:

- Lookups are scoped to the member: a record, wallet, NFT or loan that is not theirs is Undescribable. Update-type steps (HolonUpdate,
  HolonInteract, WalletUpdate) state field, old value, new value for every field they change; more than 12 changed items, or none, is
  Undescribable (a change set that cannot be enumerated cannot be approved).
- A value the step WRITES is shown exactly when short and clean, summarised by size ("5000 characters") when over 64 characters, and
  refuses the step when short but unclean (`Written`); identifiers used verbatim (metadata keys, a propagate property) go through `Exact`.
  Stored values are cleaned for display only (`Stored`). The exit check in `RenderAsync` still refuses any title or fact that needs cleaning.
- A carried fee approval (`FeeAuthorization`, `ProtocolCostAuthorization`) is Undescribable; without one, only a zero-fee quote proceeds
  (`NftNativeFeePolicy.IsAuthorized`), which is what "Fees paid by" says. Titles carry counts, ids and fixed words, not author text.
- `ConfigTypeOf(kind)` is the type each renderer parses; a registry entry that exists must equal it (HolonCompose and NftMint are
  config-free in the registry but parse `IdConfig` / `NftMintRequest` in their handlers).

`MemberStepExplanations` is the honest page for member kinds with no renderer: what the step does, why it cannot be approved here, and a
first-party link where one exists (`link` on the step view). Every Member kind is rendered or listed there
(`Every_member_step_kind_is_rendered_or_explicitly_not_approvable_here`), and `canPreAuthorise` is `CanPreAuthorise(kind) && approvable`.
Each entry is a kind where a faithful description needs data the step does not carry: WalletCreate (an author-supplied address nothing
proves is the member's; `WalletManager.CreateAsync` only records an External row), Swap/Bridge/Back/Refund/CredentialRevoke (outcome fixed at
run time), Hold/Release/HoldRefund/ReleaseIntoHold (only run against a custody mandate), BlockchainExecute (free-form config),
ActionGraphBundleGenerate/Deploy and FungibleTokenCreate (no node-side read model of the request yet). A "member does it, the run resumes"
path would need engine work (a Member step that completes from a first-party action and re-admits the run); it is not built.
Flow coverage limits, so nobody re-derives them: GovernanceProposalCreate/Tally have renderers (unit-tested) but the connector refuses to publish them ("awaits its required authority and durable recovery review"), Grant fails admission on a simulated-only node (its rail defaults to Algorand), and NFT mint/transfer/burn are a durable multi-stage lifecycle that waits for the participant's own controls, so their flow assertion stops at "the approved step reached the lifecycle".
Tests: `tests/AZOA.WebAPI.Tests/Actions/ActionStepPolicyTests.cs`, `tests/AZOA.WebAPI.IntegrationTests/MemberApprovals/MemberStepRendererFlowTests.cs`.

## §preauthorisation

A standing "don't ask again" is bound to (member, connection, workflow, published version hash, NODE id, the values the member saw): id =
`H("node-v2"|member|grant|workflow|version|kind|node|scope)` with `scope = H(resolved config) | affected-records fingerprint` (`MemberApprovalGate.ScopeOf`;
the run id and upstream timestamps inside the frozen input are not part of it). At admission `IsPreauthorisedAsync` re-renders the step and matches only if it is
still approvable AND the key equals a live row; a different target, different values, another node of the same kind or a new version parks normally.
Rows written under the Phase 1 kind-wide key match nothing and are not listed (new rows keep `StepKind = Kind|NodeId|Title`; legacy rows have no `|`). No schema change.
System records: for connector-started runs the engine refuses HolonUpdate/Interact/Propagate/Clone/Delete/MoveSubtree on any record (or owned descendant)
with a non-empty asset type, and refuses giving a record one (`ReservedTargetRefusalAsync`, called from `ActionNodeStepHandler`); the renderer is Undescribable for them too.

## §claims

Every sentence a renderer states, and the code that proves it (kept short on purpose; remove a line before adding an unproven one):

| Said on the page | Proven by |
|---|---|
| Update/Interact write only the listed fields | `HolonManager.UpdateAsync` (non-null fields, metadata merged per key), `InteractAsync` |
| Propagate changes the owned records only, others left alone | `HolonManager.PropagateAsync` (`IsOwnedBy` filter) |
| Compose receives names, counts, depth, types, chain ids, metadata key names, dates | `HolonManager.ComposeAsync` (`HolonComposition`) |
| Clone creates a copy you own, original untouched | `HolonManager.CloneAsync` (`UserId = userId`, only the clone is upserted) |
| Previous default wallet stops being default | `WalletManager.UpdateAsync` (`UnsetPreviousDefaultAsync`) |
| Loan line adds a ledger row, no money moves, tracker status mirrored | `LoanRepaymentRecordNodeHandler` (`CreateAsync`, `MirrorStatusAsync`) |
| Proposal public, electorate = tenant members fixed at creation | `ConsumerGovernanceService.cs:51,60,80` |
| Tally records the result; running again returns it | `Finalization.cs:21,33` |
| Platform fee none without a fee approval | `NftNativeFeePolicy.IsAuthorized` (zero quote only); network fees are not covered by it, so live chains say they may apply |

Value classes: short written values (names, provider, chain, token id, metadata values) are shown in full or the step is Undescribable; links are
http(s) only with the host called out; long free text (descriptions, memos) is shown whole in a scrollable block, the device-signed line carries a
prefix plus the exact character count, and `MemberStepRenderer.Digest` covers the full text (it hashes every fact's label and value).
A subtree step walks at most 500 records, otherwise `RenderedStep.TooLarge`; a render is reused for 5 s per (member, kind, frozen hash).

## §page-support

- Rate limits: `MemberApprovalsController` reads (GET) use the ordinary per-identity limit; every write keeps `financial` (10/min/user).
  The approval page polls while the authenticator decides (`useBackoffPolling`: 3 s growing to 10 s, paused while the tab is hidden, waits at
  least `Retry-After`, and a 429 is never shown as an error). `ApprovalReadLimitTests` pins both halves.
- Stop: `POST runs/{id}/stop` answers 204 (nothing ran), or 200 `{ code: RUN_STOPPED_AFTER_STEPS_RAN, message, stepsAlreadyRan, steps:
  [{ nodeId, kind, name }] }` (names cleaned) computed by the gate with the same test `ActionManager.EndRunAsync` reports by. No MCP tool
  relays a stop (the connector has no stop tool), so there is nothing to update there.
- Device activity: `GET api/stepup/devices/events` (first-party session only) lists the member's own `step_up_device_audit` rows as `added` /
  `removal_requested` plus a derived `removed` (the device's removal time has passed), each with `sent | failed | skipped` (no_address and
  mail_disabled are `skipped`). The audit table only records `enrolled` and `removal_requested` (schema asserts), so `removed` is derived, not
  stored. `GET api/stepup/devices` adds `canApproveFrom` from `DeviceApprovalDelay`, the one place the new-device delay and onboarding
  exemption are computed (the gate refuses with the same rule).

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
- Invariant: an owner's explicit revocation of a member (grants API, live=false) always persists as a revoked row with source
  `owner` (and removes them from the invite list), whatever the run access or publish state and whether a row existed; projection
  never reopens or overwrites it and the start check refuses on it. Only an explicit owner re-grant or invite reopens it.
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
