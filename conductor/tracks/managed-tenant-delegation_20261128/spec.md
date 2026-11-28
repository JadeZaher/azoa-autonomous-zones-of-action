---
type: spec
track: managed-tenant-delegation_20261128
created: 2026-11-28
revised: 2026-11-28
status: pending
horizon: alpha
revision: 2 (after adversarial sweep: verdict RETHINK)
depends_on:
  - feat/commerce-groundwork (delivers stage 1: single resolver, three-lane inventory, handler classification test)
  - azoa-authenticator identity-tenancy §12, §13, §13.1, §13.2 (OIDC, tenant_membership roles, step-up, JCS encoding)
  - marketplace-commerce_20261128 rev 2 (a891413f) (ICommerceActingAuthority seam, never-alone list, refunds)
related:
  - tenant-consent-delegation
  - user-dapp-rbac
  - tenant-economic-workflow-ai_20261018
  - commerce-delegated-admin (follow-on track named in commerce §18)
---

# Spec: managed-tenant-delegation

**Revision 2 (2026-11-28).** Rewritten after an adversarial sweep (verdict RETHINK; report kept untracked at
`.omc/research/sweep-ogai-delegation.md`). A manager tenant (first user: OverseasGenAI) acts for client business
tenants under an explicit, revocable, capped grant. This track is the AZOA side and the **canonical owner of the
grant schema** (§5). The OGAI side is OGAI's track `venture-deployment-engine_20261128` (Gitea `overseasgenai`,
branch `docs/venture-deployment-engine`). Code citations verified at `3c36c9ab`.

## 1. Decisions

Owner decisions (2026-11-28):
- **D1** Clients become AZOA business tenants; OGAI creates and manages financial workflows on their behalf.
- **D2** v1 = managed business tenants on the shared node. No cross-node delegation.
- **D3** Bounded value execution: the client approves a workflow once on their device and sets caps and allowed
  payees; the manager may then run that workflow without asking each time; above a cap or to a new payee needs the
  client's step-up again. Caps are enforced at runtime in the value handlers and re-checked at fire time. **No
  free-standing `value:execute` scope.** "Approve once" means an enforced `ApprovalBinding` (§6), not a hash check.
- **D4** The manager is never a payee inside the client's money flows (extended to declared related parties, §7).
- **D5** OGAI builds a separate console on AZOA's API. Every console action reaches the single resolver; AZOA never
  accepts a client approval relayed by the manager; AZOA exposes a client-visible activity feed that is the record
  of truth for on-behalf actions (§10).
- **D6** Grant lifetime 90 days, renewed by the client on device; revocable at any moment.
- **D7** Delegate refunds alone up to a client-set cap; above it client step-up; unset = never alone. **Not in v1
  of this track:** refunds become delegable only after the commerce track ships refunds and its delegate hooks
  (commerce Phase 0b); stage 7 below.
- **D8 Node operator (decided 2026-11-28).** The shared node is operated by an entity **separate from OGAI**
  (PrimusNeo or Escherbridge). OGAI is only a tenant holding grants (identity §13.2). **Named operator (2026-11-28):**
  Escherbridge, in the OGAI client agreement and DPA.
- **D9 Caps (decided 2026-11-28).** Caps apply **both per approved workflow and per client grant; the lower wins**,
  plus a **node-set daily ceiling per manager tenant across all its clients**.
- **D10 Delegable value steps in v1 (decided 2026-11-28).** Only ordinary payments (`Transfer`) and refunds
  (`Refund`, stage 7) to client-approved payees. `Swap`, `Hold`, `Release`, `Bridge`, `BlockchainExecute`, loans,
  token creation, NFT operations and every other handler are **never-delegable in v1** (§8).
- **D12 Stack scope (2026-11-28):** v1 deploys the AZOA layer plus the OGAI venture site only; NEOS, Fractal Engine
  and AMP are later layers (OGAI spec §15).
- **D11 Two delegation forms, one resolver (decided in this track, as identity §12 assigns it).** §3.

Earlier node decisions still in force: one KYC/KYB/AML provider per node (Identomat); card payments per tenant on
the tenant's own Stripe; signed-link return URLs only for registered partner hosts; every payout batch needs manual
approval with step-up.

Assumptions (defaults taken, reversal cost noted): **A1** the manager's AI agent is its own narrower grant principal
(`principalKind=agent`: read + draft only; matches commerce §10.4 AI-agent class). **A2** the manager sees KYB status
only, never documents.

## 2. Grounding (verified at `3c36c9ab`)

**Delegation already exists.** Revision 1 said "there is no acting-for-another-tenant concept". That was wrong:
- `Helpers/ClaimsPrincipalExtensions.cs:152-156` `GetActingTenantId()` reads the `act_as_tenant` claim.
- `Services/Consent/AGENTS.md:47-76`: a tenant key with `tenant:provision` mints a 15-minute child JWT for a
  **consenting user** (`POST /api/tenant/users/{id}/credential`); endpoints opt in with
  `[DelegatedChildCredential(scope)]` (`Core/DelegatedChildCredentialAttribute.cs`); `DelegatedChildCredentialGate`
  admits per request only if the node switch is on, the minting key is live, and the user's live consent grant to the
  tenant covers the scope. `tenant:provision` is never delegated.
- `Persistence/SurrealDb/Models/ActionRun.cs:72-74` `ActingTenantId` carries it through async runs.
- 27 files under `Controllers/` and `Services/` read `GetActingTenantId`/`GetActingTenantOrPrincipalTenantId`.
- `GetActingTenantOrPrincipalTenantId` (`ClaimsPrincipalExtensions.cs:161-167`) derives the tenant from the
  principal. That contradicts "subject tenant passed explicitly", so it is **forbidden as an authority input** (§4).

Note the direction: a child credential is a *tenant acting through a consenting user's account* (user → tenant
consent). A ManagerGrant is a *tenant acting for another tenant* (tenant → tenant). Different subjects, same need:
one decision point and one audit vocabulary.

**Tenant identity today.** A tenant is a user holding an operator-issued `tenant:provision` key
(`Helpers/TenantAuthority.cs:11-25` checks API keys only). `TenantScope` needs the key scope, so a self-serve
tenant's human with a login token fails everywhere except `TenantBusinessVerification` (`Program.cs:607-610`).

**Operator power.** `Controllers/ApiKeyController.cs:28-68` lets the operator (Operator policy + recent operator
session) mint a `tenant:provision` key for any `TenantUserId` except the reserved operator identity: no client
consent, no client notice. `Services/Actions/ActionPublishApprovalPolicy.cs:39` `Update` makes publish approval an
operator-mutable, in-memory, per-replica toggle. It is **not** a client-approval seam.

**Approval bypass.** `Managers/ActionManager.cs:782-809` `ExecuteNodeAsync` strips the graph to one node
(`graph.Edges = []`) and stamps `PublishedVersionHash = source.PublishedVersionHash`. The published hash covers node
type/name/entry/terminal/config and edge shape (`Managers/AGENTS.md:647-649`) but not `InitialInputJson`
(`ActionRun.cs:37`), signal payloads (`Services/Actions/Workflow/AGENTS.md:21-22`), referenced objects or handler
code; it only makes tampering detectable (`Managers/AGENTS.md:664-667`) and `ExpectedPublishedHash` is optional
(`ActionManager.cs:1766`). The executed snapshot is `ActionRun.DefinitionSnapshotHash` (`ActionRun.cs:33`).

**Handlers.** `Services/Actions/Handlers/` has 50+ `INodeHandler`s; value or authority effects include Transfer,
Swap, Hold, Release, Refund, Bridge, BlockchainExecute, NftTransfer/Mint/Burn, LoanOpen, Grant,
FungibleTokenCreate, WalletDelete, CredentialRevoke, ActionGraphBundleDeploy. None of Transfer/Swap/Hold calls
`KybGate.RequireVerifiedTenantAsync` (`Services/Kyb/KybGate.cs:48`).

**Scheduler.** Version CAS and atomic quota reservation already exist (`Services/Actions/Workflow/AGENTS.md:7-8,
22-23`); timers never re-arm on resume (`:17-18`); runs park in `AwaitingTimer`/`AwaitingSignal` (`ActionRun.cs:53-56`).

## 3. One authority model (D11)

**Decision:** child credentials are **re-expressed through the resolver**, not merged into ManagerGrant, and
ManagerGrant is a second grant kind evaluated by the same resolver.

```
ResolveAuthority(principal, subjectTenant, requiredScope, ctx)
  -> Owner(membershipOrKey)
   | Delegate(kind: ChildCredential(consentGrantId, issuingKeyId) | ManagerGrant(grantId, epoch))
   | Denied(reason)
```

Why this option:
- The child-credential path is shipped and its admission runs at token validation (`OnTokenValidated`); moving it
  into ManagerGrant storage would change behaviour of a live feature and its consent semantics (user → tenant).
- The groundwork branch already routes the owner-key and child-credential paths through one resolver with **no
  behaviour change** (stage 1). Adding ManagerGrant as another `Delegate` kind keeps one decision point, one
  revocation check per request, and one audit record without a migration.
- The forbidden alternative (two gates) is what the sweep found: two revocation paths, two audit vocabularies.

Rules:
- The subject tenant is always passed explicitly (route tenant, then the loaded resource's `tenant_id` re-checked in
  the service layer). `GetActingTenantOrPrincipalTenantId` and any principal-derived tenant are forbidden as an
  authority input (architecture test).
- **A manager principal is never issued an `act_as_tenant` token** (identity §12). Issuance refuses when the target
  user is a member of a tenant that holds any ManagerGrant as manager; the gate refuses at admission too.
- **OIDC tokens carry identity only** (`token_use=oidc_*`) and are refused by the API auth pipeline. The OIDC `act`
  claim does **not** replace `act_as_tenant`; delegated authority uses AZOA-issued credentials only.
- Grant rows are read per request (never cached in a token); timers and resumed runs call the resolver at fire time.
- **One audit vocabulary**: `{actorIdentity, actingTenant, subjectTenant, authorityKind, grantId|childCredentialId,
  grantEpoch}`. The commerce fields `acted_by`, `acting_for_tenant_id`, `via_grant_id` map 1:1 onto
  `actorIdentity`, `subjectTenant`, `grantId`; `ActionRun.ActingTenantId` / `OperationLog.acting_tenant_id` map onto
  `actingTenant` for the child-credential kind. New code writes the unified record; existing columns stay as
  projections.
- Human step-up subjects resolve through a **TenantRole policy** (identity §13.1): a first-party login subject with
  an active `tenant_membership` role for the explicitly named subject tenant, evaluated through this resolver,
  never an inline scope check.

## 4. Authority inventory (three lanes)

The architecture test inventories every reference to `AzoaScopes.TenantProvision`, `TenantScope`,
`act_as_tenant`/`GetActingTenantId`, and `HasScope(...)` **including scopes built from a variable**. Policy
attributes count as call sites. Each row sits in one lane; an unlisted reference fails the build.

| Lane | Meaning | Rows include |
|---|---|---|
| **caller-authority** | decides whether this caller may act on this tenant; must go through the resolver | inline `HasScope(TenantProvision)` at `FiatCheckoutController.cs:260`, `FiatPayoutController.cs:226`, `ProjectTreasuryTenantController.cs:160`, `TenantPriceScheduleController.cs:280`, `Services/Fiat/OffRamp/TenantPayoutBalanceController.cs:96`; policy lambdas `Program.cs:603,609`; `[Authorize(Policy="TenantScope")]` on `WalletAuthController.cs:70`, `MemberHandoffController.cs:14`, `TenantController.cs:25`, `TenantConsentController.cs:13`, `ProjectTreasuryTenantController.cs:61`; `TenantBusinessVerificationController.cs:14`; `TenantAuthority` callers (`ConsumerGovernanceService.cs:30`, `.Finalization.cs:19`, `KybService.cs:34,86`, `KybHostedSessionOutcomeHandler.cs:29`); every `GetActingTenantId` reader |
| **consent-binding** | names the scope a consent or fence must carry; not a caller test | `TenantController.BindConsentAsync` (`:65,:176,:187`), `SigningAuthorityFence.ForConsent`, `TenantCustodialAuthorityFence`, `Managers/TenantManager.cs:279` (strips `tenant:provision` from delegated scopes) |
| **storage-predicate** | DB-side scope predicate | `Providers/Stores/Surreal/SurrealUserStore.cs:337`, `SurrealGovernanceStore.cs:127` |

Rules: each consent-binding row is signed by a second reviewer. `Core/Networking/RateLimitPartitionKey.cs:29` is not
authority (it picks a rate-limit bucket); it gets a reviewed `non-authority` exemption row rather than a fourth lane.
The KYB caller `Providers/Fiat/FiatRailProvider.cs:524` is added to the KYB caller list. This reconciles identity
§12 ("fail any `TenantProvision` check outside the resolver") with consent-binding uses: the test fails any
*caller-authority* check outside the resolver and any unlisted row in the other lanes.

## 5. Canonical grant schema (this track owns it)

Identity §12.1 (now mirroring this section as canonical) and commerce §10.4 mirror these fields; a change here is a change there.

```
ManagerGrant {
  id, version, epoch,                          // epoch bumps on revoke/kill switch; checked at admission
  managerTenantId, clientTenantId,
  principalKind: manager | agent,              // A1; agent = read + draft only
  scopes[]: workflow:read | workflow:draft | workflow:publish-request | kyb:assist | value:propose
            // never value:execute, never tenant:provision
  limits {
    caps[]: { asset, decimals, perTxMaxMinor, perUtcDayMaxMinor, perRolling24hMaxMinor },  // money = (asset, minor units)
    refundCap?: { asset, maxMinor, windowDays (default 7), perOrder: true },             // D7, stage 7; = commerce refund_cap_minor
    payeeAllowlist[]: { payeeId, accountFingerprint },   // fingerprint of the resolved account, not the payee id
    assetAllowlist[]
  },
  expiresAt (<= issuedAt + 90d), renewedAt?,
  grantedBy { clientAzoaId, role: owner, stepUpProofId },
  revokedAt?, revokedBy?, relinquishedAt?, createdAt
}

WorkflowApproval {
  id, grantId, clientTenantId, workflowId,
  binding: ApprovalBinding,                    // §6
  caps[] (each <= grant caps), payeeAllowlist[] (subset of grant's),
  approvedBy { clientAzoaId, role: owner, stepUpProofId }, approvedAt, revokedAt?
}

ManagerCeiling { managerTenantId, caps[] (asset, perUtcDayMaxMinor, perRolling24hMaxMinor), setBy: operator }  // D9
RelatedPartyDeclaration { managerTenantId, parties[] (tenantId | azoaId | accountFingerprint), declaredAt }    // D4
```

Fields identity §12 must add: `epoch`, `principalKind`, `limits.caps[]` typed as (asset, minor units),
`limits.refundCap`, `payeeAllowlist[].accountFingerprint`, `WorkflowApproval.binding`. Commerce must express
`refund_cap_minor` as `limits.refundCap.maxMinor` with its asset, window and per-order rule (commerce §10.4 already
makes it cumulative over a rolling 7-day window and per order).

## 6. ApprovalBinding (D3 enforced)

`binding = SHA3-256(JCS(detail))` using the identity §13.1 encoding (RFC 8785 restricted: sorted keys, safe integers
only, money as integer minor units, large amounts as decimal strings with `currency`; at most 50 lines and 64 KiB per
approval). `detail` is shown on the client's device and signed (WYSIWYS):

```
{ tenant, workflowId, definitionSnapshotHash,      // the executed snapshot (ActionRun.DefinitionSnapshotHash), not only PublishedVersionHash
  entryNodeId, nodes:[{id, type, configHash}],
  inputSchemaHash, boundParameters:{frozen:{...}, allowList:{name:[values]}},
  payees:[{payeeId, accountFingerprint}],
  referencedObjects:[{kind, id, version}],         // holons, price schedules
  handlerContracts:[{type, contractVersion}],
  caps:[...], assets:[...] }
```

Enforcement:
- Every value step recomputes the binding from what is about to execute; mismatch **parks the step**
  `awaiting_client_stepup`; it never falls back to running. `ExpectedPublishedHash` becomes mandatory for delegates.
- A delegate is **refused** on `ExecuteNodeAsync` (single-node execution), fork, and re-run-from-node.
- Signal payloads that feed a value step must be in `boundParameters`; otherwise the step parks.
- A payee whose account changes (e.g. a seller swaps its Stripe connected account) changes the fingerprint, so the
  next run parks. This closes the gap that commerce's `commerce.payee_account.change` row cannot see.
- **Un-approvable node types:** a workflow whose value step reads inputs from manager-writable data (Holon
  Create/Update outputs, Condition predicates over manager-writable scopes, price schedules the manager may edit)
  cannot be approved for delegate execution.
- A handler deploy that bumps `contractVersion` invalidates bindings that name it (re-approval).
- The designer's planning checkpoints do not enforce approvals or caps (`WorkflowDesignerCatalog.cs:67`); AI-drafted
  approval or cap nodes are never shown to the client as enforcement.

## 7. Caps, payees and value execution (D3, D9, D10)

- Money is `(asset, minor units)`; a cap applies only to its asset; an unlisted asset is refused.
- Windows: **UTC calendar day and rolling 24h**, both checked.
- Effective cap = min(approval cap, grant cap); then the **ManagerCeiling** across all the manager's clients.
- **Reserve-then-commit:** in the same Surreal transaction as node admission, write reservation rows keyed
  (grant, window), (approval, window) and (managerTenant, window); bounded retry on write conflict (the groundwork
  write-conflict helper); commit on success, release on failure or compensation. Parked steps and pending holds count
  against headroom.
- At execution each delegable handler checks: resolver `Delegate(ManagerGrant)` with current epoch; binding match;
  KYB of the client tenant (`RequireVerifiedTenantAsync`); payee in approval allow-list with matching fingerprint;
  payee not the manager tenant, its principals, or a declared related party; caps reserved.
- Breach parks the step `awaiting_client_stepup`, expiry = min(step expiry, grant expiry).

## 8. Handler classification (D10)

Every `INodeHandler` is classified `no-value | value-capped | never-delegable`; the test fails on any unclassified
handler; **default never-delegable**. v1: `value-capped` = `Transfer` (stage 6) and `Refund` (stage 7 only).
Never-delegable in v1 include `Swap`, `Hold`, `Release`, `Bridge`, `BlockchainExecute`, `LoanOpen`,
`FungibleTokenCreate`, `NftTransfer/Mint/Burn`, `Grant`, `WalletDelete`, `CredentialRevoke`,
`ActionGraphBundleDeploy`. A workflow containing a never-delegable node can still be run by the client; a delegate
run reaching one parks for the client.

## 9. Revocation, expiry, compensation

- Revocation, expiry and the kill switches bump the grant `epoch`; admission checks the epoch in the same transaction
  as the cap reservation.
- At fire time a timer or resumed run whose grant is revoked or expired is denied; the run goes `Cancelled` with
  reason `grant_revoked`/`grant_expired`. **Compensation still runs** (undo is allowed, extension never).
- Parked steps expire at min(step expiry, grant expiry). **Renewal does not revive cancelled runs.**
- Kill switches: client "stop all delegate activity" (revokes grant and approvals); **node kill switch per manager
  tenant** (revokes every grant held by that manager), callable by the operator, visible in each client's feed.
- The manager may not relinquish a grant while runs it started are parked or in flight without a client notice in
  the feed; relinquish never cancels compensation.

## 10. Human roles, step-up, never-alone

Roles exactly as identity §13: `tenant_membership` roles `owner`, `finance_approver`, `member`; `owner` does not
imply `finance_approver`. A step-up names `subjectTenant` + `requiredRole`; **an API key or child credential can
never satisfy a step-up**. Owner recovery goes through AZOA's own recovery (identity §6.4) or a second owner, never
through a managing tenant or any ManagerGrant.

Never alone (client step-up on the client's device, role in brackets; money approvals need `finance_approver`,
configuration and trust changes need `owner`, as in commerce rev 2): the commerce §10.3 list; plus grant
issue/renew/widen/re-cap [owner] (`delegation.grant.change`, never delegatable); workflow approval [owner]; any run
above cap or to a new payee [owner]; refund above `refundCap` [finance_approver per identity §13]; KYB submission
[owner]; related-party payee approval [owner].

## 11. Operator bounds (D8)

Trust assumption, stated: **the node operator (Escherbridge, not OGAI) holds power above every grant
today** — it can mint a tenant key for any tenant and toggle publish approval. The grant model bounds the manager,
not the operator. Limits this track adds (identity §12 operator rule):
- Minting `tenant:provision` for an existing self-serve tenant is refused without that tenant owner's step-up.
- Every operator action on a tenant's resources is projected into that tenant's activity feed.
- `ActionPublishApprovalPolicy` becomes durable (persisted, not per replica) and audited; it is not used for client
  approval.
- The OGAI agreement and DPA name Escherbridge as the operator (D8).

## 12. Activity feed (record of truth)

Append-only, per subject tenant, built from the unified audit record (§3) plus operator actions. Hash-chained per
tenant (`prev_hash`) for tamper evidence; retention at least 7 years or the client's regulatory minimum; the client
can export it (JSON + chain verification). The manager console reads it; it never writes it.

## 13. Weak points remaining

1. Fingerprinting payee accounts depends on each rail exposing a stable account identity (Stripe connected account
   id + external account; chain address); off-rail payees cannot be delegated until they do.
2. "Manager-writable data" (§6) is a judgement per node type; the classification needs the same second-reviewer rule
   as consent-binding rows.
3. Tenant step-up needs `feat/oidc-provider` merged; stages 2-7 wait on it.

## 14. Review findings not adopted

| Finding | Reason |
|---|---|
| H2 role set `owner|admin` | Superseded by identity §13 roles (`owner`, `finance_approver`, `member`). |
| H1 RateLimitPartitionKey as an authority lane row | It picks a rate-limit bucket; recorded as a reviewed `non-authority` exemption, not a lane. |
| C1 option (a) "ManagerGrant inside the child-credential gate" | Child credentials are user → tenant consent admitted at token validation; merging would change a shipped feature. Option (b) chosen (§3). |
| Sweep Q3 "Transfer and Refund to off-chain or fiat payees only" | Owner decided Transfer and refunds to client-approved payees (D10); account fingerprints (§6) cover on-chain addresses too. |
| Sweep Q5 recommendation (AZOA tenant + sign-in + OGAI site) | The stack is four layers (OGAI spec §2); owner set v1 to AZOA + OGAI site (D12). |

## 15. Not in this track

- Stage 1 implementation detail: delivered by `feat/commerce-groundwork` (not re-planned here).
- Identity, tenant creation in the authorize flow, `tenant_membership`, device step-up — azoa-authenticator.
- Commerce data model, refunds, never-alone enforcement — `marketplace-commerce_20261128`; this track supplies the real
  `ICommerceActingAuthority`. Grant issuance UX and agency-console token rules beyond the seam are commerce's
  follow-on `commerce-delegated-admin`, which consumes §5.
- OGAI console, billing, engine — OGAI `venture-deployment-engine_20261128`.
- Cross-node delegation, dedicated nodes, `value:execute`, AI designer moving funds, any value handler beyond D10.
