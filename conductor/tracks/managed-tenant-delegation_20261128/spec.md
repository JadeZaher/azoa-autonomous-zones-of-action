---
type: spec
track: managed-tenant-delegation_20261128
created: 2026-11-28
status: pending
horizon: alpha
depends_on:
  - azoa-authenticator identity-tenancy (OIDC, device step-up, RFC 8693 act; §12 reserved for delegation)
  - marketplace-commerce_20261128 (ICommerceActingAuthority seam, never-alone list)
related:
  - tenant-consent-delegation
  - user-dapp-rbac
  - tenant-economic-workflow-ai_20261018
---

# Spec: managed-tenant-delegation

**FIRST DRAFT (2026-11-28), written for an adversarial design sweep.** A manager tenant (first user: OverseasGenAI)
acts for client business tenants under an explicit, revocable, capped grant. This track is the AZOA-side authority
work. The OGAI side (applications, deployment engine, agency billing, console) is OGAI's track
`venture-deployment-engine_20261128` (Gitea `overseasgenai`, branch `docs/venture-deployment-engine`).

## 1. Owner decisions (2026-11-28)

- **D1** Clients become AZOA business tenants; OGAI creates and manages financial workflows on their behalf.
- **D2** v1 = managed business tenants on the shared node. No cross-node delegation.
- **D3** Bounded value execution: the client approves a workflow **once on their device** and sets per-payment and
  per-day caps and allowed payees; the manager may then run that workflow without asking each time; above a cap or
  to a new payee needs the client's step-up again. Caps are enforced **at runtime in the value handlers** and
  re-checked at fire time. **No free-standing `value:execute` scope.**
- **D4** The manager is never a payee inside the client's money flows.
- **D5** OGAI builds a separate console on AZOA's API. Consequences for AZOA: every console action reaches the single
  resolver; AZOA never accepts a client approval relayed by the manager (step-up runs on the client's device against
  the client's own subject); AZOA exposes a **client-visible activity feed** that is the record of truth for on-behalf
  actions.
- **D6** Grant lifetime 90 days, renewed by the client on device; revocable any moment.
- **D7** Delegate refunds alone up to a per-grant refund cap the client set; above it client step-up; unset = never alone.
- Earlier node decisions still in force: one KYC/KYB/AML provider per node (Identomat); card payments per tenant on the
  tenant's own Stripe; signed-link return URLs only for registered partner hosts; every payout batch needs manual
  approval with step-up by default.

**Assumptions (defaults taken):** A1 the manager's AI agent is its own narrower grant principal (read + draft only);
A2 the manager sees KYB status only, never documents.

## 2. Grounding (verified at `1e16598f`)

- A tenant is a user holding an active `tenant:provision` key: `Helpers/TenantAuthority.cs:11-25`. Only the node
  operator issues it: `Controllers/ApiKeyController.cs:28-30` (`[HttpPost("tenant")]`, `Operator` +
  `RecentNodeOperatorSession`). There is no "acting for another tenant" concept.
- Authority checks are scattered — inline `User.HasScope(AzoaScopes.TenantProvision)` at
  `Controllers/FiatCheckoutController.cs:260`, `Controllers/FiatPayoutController.cs:226`,
  `Controllers/ProjectTreasuryTenantController.cs:160`, `Controllers/TenantPriceScheduleController.cs:280`, **and**
  (found in this pass) `Services/Fiat/OffRamp/TenantPayoutBalanceController.cs:96` plus the policy lambdas at
  `Program.cs:603,609`.
- A second, distinct mechanism uses `TenantProvision` as a *consent-binding* requirement
  (`BindConsentAsync(..., [AzoaScopes.TenantProvision])`, `SigningAuthorityFence.ForConsent`,
  `TenantCustodialAuthorityFence`, Surreal stores). These are not ad-hoc caller checks and must be **classified**, not
  forbidden, by the architecture test (§4).
- KYB gate: `Services/Kyb/KybGate.cs:48` `RequireVerifiedTenantAsync`. Callers: `TenantConsentGate.cs:103`
  (`KybCapability.TenantOnBehalfValue`), `OffRampService.cs:971`, `TenantPriceScheduleController.cs:144`,
  `TenantCustodialAccountManager.cs:68`. **None** of `Services/Actions/Handlers/{Transfer,Swap,Hold}NodeHandler.cs`
  calls it.
- The workflow designer is planning-only and refuses funds movement: `Services/Actions/Designer/WorkflowDesignerCatalog.cs:66`.
  "Planning checkpoints do not enforce approvals, spending caps…" (line 67). Runtime caps and approval nodes do not exist;
  `Services/Actions/ActionPublishApprovalPolicy.cs` exists and is the likely seam for publish approval.
- There is no tenant-side step-up guard in this repo; step-up exists only for node admins
  (`Services/NodeAdmin/*`). Client device step-up comes from azoa-authenticator.
- Architecture tests live in `tests/AZOA.WebAPI.Tests/Architecture/` (e.g. `CrossTenantGateTests.cs` with lane
  inventories under `Inventories/CrossTenant/`).

## 3. Model

```
ManagerGrant {
  id, version,
  managerTenantId, clientTenantId,
  principalKind: manager | agent            // A1: agent grants are a strict subset
  scopes[]:  workflow:read | workflow:draft | workflow:publish-request | kyb:assist | value:propose
             // never value:execute, never tenant:provision
  limits { perTxMax, perDayMax, refundCap?, payeeAllowlist[], assetAllowlist[] }   // D3, D7
  approvalPolicy,                           // default: client step-up for publish/activation
  expiresAt (= issuedAt + 90d, D6), renewedAt?,
  grantedBy { clientPrincipalId, stepUpProofId },
  revokedAt?, revokedBy?, relinquishedAt?
}

WorkflowApproval {                          // D3: the only route to value execution
  id, grantId, clientTenantId, workflowId, versionHash,   // binds to the exact graph + params
  caps { perTxMax, perDayMax }, payeeAllowlist[],         // ≤ grant limits
  approvedBy { clientPrincipalId, stepUpProofId }, approvedAt, revokedAt?
}
```

**One resolver**: `ResolveAuthority(principal, subjectTenant, requiredScope) → Owner | Delegate(grant) | Denied`.
The subject tenant is always passed explicitly (never inferred from the caller); the grant is read per request, never
cached in a token, so revocation and expiry take effect on the next request. Durable timers and resumed runs call it
again at fire time. Token shape follows RFC 8693 `act` from the authenticator; AZOA treats `act` as a claim to verify,
not as authority.

**Value execution (D3)** happens only when a run's graph hash matches an active `WorkflowApproval`, and each value
handler (Transfer, Swap, Hold, payouts/refunds) checks, at execution: KYB of the client tenant; payee ∈ approval
allow-list and ≠ manager tenant or any of its principals (D4); amount ≤ perTxMax; day total + amount ≤ perDayMax for
both the approval and the grant (lower wins — open Q1); refunds against `refundCap` (D7). A breach does not fail the
run silently: it parks the step as `awaiting_client_stepup` with an expiry.

**Never alone, whatever the grant says** (client step-up on the client's device): everything on the commerce list
(`marketplace-commerce_20261128` spec §17: payee account change, Stripe credentials, payout batch approve, payee add,
policy activate) plus: grant issue/renew/widen, workflow approval, any run above cap, any new payee, refund above
`refundCap`, KYB submission.

**Audit**: every on-behalf command records `acted_by`, `acting_for_tenant_id`, `via_grant_id` (same fields the
commerce track puts on every command) and is projected into a **client-visible activity feed** (D5).

## 4. Architecture rule

A new test in `tests/AZOA.WebAPI.Tests/Architecture/` fails if any controller/service checks
`AzoaScopes.TenantProvision` as a caller-authority test outside the resolver. Consent-binding uses (§2) are listed in
an inventory with a reason, in the style of `CrossTenantGateTests` lane inventories, so new ones need a reviewed row.

## 5. Weak points (attack first)

1. The inventory split between "caller authority" and "consent binding" is a judgement per call site; a wrong
   classification hides a bypass.
2. `WorkflowApproval.versionHash` — what is hashed (graph, node configs, bound params, referenced holons?) decides
   whether an approved workflow can be steered after approval.
3. Per-day caps need an atomic counter across concurrent runs and replicas (SurrealDB transaction); not designed.
4. Parked `awaiting_client_stepup` steps plus 90-day expiry: what happens to a parked step when the grant expires.
5. Tenant step-up depends on the authenticator's device step-up being callable for a tenant subject; unconfirmed.

## 6. Open questions for the owner

Shared list with the OGAI track (3 total across both; this track holds two).

1. **Do caps apply per grant, per workflow, or both?** (a) per workflow; (b) per grant; (c) both, lower wins.
   *Recommendation:* (c); (a) lets N approved workflows multiply the daily loss.
2. **Who operates the shared node, and does the manager get any operator power?** (a) a separate operator, the
   manager is only a tenant + grantee; (b) the manager operates the node too. *Recommendation:* (a); under (b) the
   operator can mint `tenant:provision` keys and the grant is decorative.

(The third — what the "PrimusNeo stack" comprises — is in the OGAI track; no definition exists in this repo beyond
the `primusneo.com` brand link in `frontend/src/components/landing/sisters.ts`.)

## 7. What is deliberately not in this track

- Identity, account/tenant creation inside the authorize flow, device step-up, token `act` minting — azoa-authenticator.
- Commerce data model, per-tenant Stripe, commerce never-alone enforcement — `marketplace-commerce_20261128`; this
  track only supplies the real `ICommerceActingAuthority` implementation.
- OGAI onboarding UI, console, agency billing and entitlement — OGAI `venture-deployment-engine_20261128` (stage 6 of
  the original staging lives there).
- Cross-node delegation, dedicated nodes, a free-standing `value:execute` scope, letting the AI designer move funds.
