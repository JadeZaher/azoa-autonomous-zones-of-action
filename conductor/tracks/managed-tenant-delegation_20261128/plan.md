---
type: plan
track: managed-tenant-delegation_20261128
created: 2026-11-28
status: pending
---

# Plan: managed-tenant-delegation

Five independently shippable stages, smallest first. **Stage 1 has no dependencies.** Every stage: flow tests through
the real controllers and SurrealDB test instance (fakes only at the process edge: Identomat, Stripe, chain RPC,
authenticator step-up endpoint, clock), a **`/security-review`** in a separate context prompted to refute, a
`/code-review` (`high` from stage 3), and a one-line verdict in the review ledger. One test sweep at the end of each stage.

## Stage 1 — Close the authority gaps (no dependencies) · ~3 days

Goal: one resolver, Owner-only for now; every caller-authority check routed through it; KYB enforced on value handlers.

- [ ] `ResolveAuthority(principal, subjectTenant, requiredScope)` returning `Owner | Denied` (Delegate added in stage 3);
      `TenantAuthority.CheckAsync` becomes its implementation.
- [ ] Replace inline checks at `FiatCheckoutController.cs:260`, `FiatPayoutController.cs:226`,
      `ProjectTreasuryTenantController.cs:160`, `TenantPriceScheduleController.cs:280`,
      `TenantPayoutBalanceController.cs:96`; subject tenant passed explicitly at each.
- [ ] `RequireVerifiedTenantAsync` in `TransferNodeHandler`, `SwapNodeHandler`, `HoldNodeHandler` for the run's tenant.
- [ ] Architecture test + inventory classifying the consent-binding uses (spec §4).
- Flow tests: **unrelated tenant** — tenant A's key calling checkout/payout/price-schedule for tenant B → 403, no row
  written; a Transfer run for a tenant with no approved KYB → refused before any chain call; architecture test goes red
  when a new inline `HasScope(TenantProvision)` is added (mutation check).
- Gate: security review verdict; zero behaviour change for legitimate owners (existing integration tests green).

## Stage 2 — Self-serve tenants and client-started KYB · ~5 days

Depends on: azoa-authenticator registered-client authorize flow creating the business tenant; commerce Phase 0
(self-serve tenants as rows) — coordinate, do not duplicate.

- [ ] Tenant created as data from the authenticator's authorize flow (no operator key issuance for this path).
- [ ] The tenant starts its own Identomat KYB session; status readable by the tenant.
- Flow tests: a new venture tenant comes into existence only via the registered client flow; public registration
  stays closed; KYB approve/reject via the Identomat fake flips the gate.
- Gate: security review; operator path (`POST /api/apikey/tenant`) unchanged.

## Stage 3 — Grants, on-behalf audit, read/draft delegation · ~6 days

Depends on: stage 1; authenticator device step-up callable for a tenant subject (grant issuance).

- [ ] `ManagerGrant` table, issue (client step-up), renew (client step-up, 90 days, D6), revoke, relinquish.
- [ ] Resolver returns `Delegate(grant)`; scopes `workflow:read`, `workflow:draft`, `kyb:assist`; agent principals (A1).
- [ ] `acted_by` / `acting_for_tenant_id` / `via_grant_id` on every on-behalf command; client-visible activity feed (D5).
- [ ] Real `ICommerceActingAuthority` backed by the resolver.
- Flow tests: **unrelated tenant** — manager with a grant from client A reads client B → refused; **revoked grant** →
  next request refused (no token cache); **expired grant** (day 91, clock fake) → refused; agent principal attempting
  anything beyond read/draft → refused; every allowed action appears in the client's feed with both principals.
- Gate: security review + code review high.

## Stage 4 — Client approval, dry-run, payee allow-list · ~6 days

Depends on: stage 3.

- [ ] `workflow:publish-request` creates a pending approval; client approves on device (step-up) → `WorkflowApproval`
      bound to `versionHash`, caps and payee list (≤ grant limits); likely via `ActionPublishApprovalPolicy`.
- [ ] Dry-run of an approved workflow returns the value steps it would take with cap headroom; no side effects.
- [ ] Never-alone list enforced (spec §3).
- Flow tests: **manager-as-payee** — approval naming the manager tenant (or any of its principals) as payee → refused;
  edited workflow after approval → hash mismatch, needs re-approval; delegate alone on each never-alone action → refused,
  with client step-up → succeeds and records both principals; an approval relayed by the manager without the client's
  device proof → refused.
- Gate: security review + code review high.

## Stage 5 — Capped value execution and kill switches · ~7 days

Depends on: stage 4; legal review (OGAI spec §12); commerce payout/refund paths for D7.

- [ ] Value handlers check approval, KYB, payee allow-list, per-tx and per-day caps (atomic counter), refund cap (D7)
      at execution; breach parks the step `awaiting_client_stepup`.
- [ ] Timers and resumed runs call the resolver and re-check the approval at fire time.
- [ ] Kill switches: client "stop all delegate activity" (revokes grant and approvals at once); node-level switch.
- Flow tests: run within caps executes without prompting; second payment crossing the per-day cap → parked; two
  concurrent runs racing the cap → at most one succeeds; new payee → parked; **timer firing after revocation** → refused
  at fire time, no chain call; refund under refund cap alone → ok, above → parked, refund cap unset → parked.
- Gate: security review + code review high + owner sign-off before enabling in production (flag off by default).

## Review ledger

| Stage | Security review | Code review | Verdict |
|---|---|---|---|
| draft | adversarial design sweep pending | — | — |
