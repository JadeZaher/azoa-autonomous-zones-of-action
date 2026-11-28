---
type: plan
track: managed-tenant-delegation_20261128
created: 2026-11-28
revised: 2026-11-28
status: pending
revision: 2 (after adversarial sweep)
---

# Plan: managed-tenant-delegation

Seven stages. Estimates were re-sized after the sweep (revision 1 was 2-3x low) and assume one implementer. Every
stage: flow tests through the real controllers and SurrealDB test instance (fakes only at the process edge:
Identomat, Stripe, chain RPC, authenticator step-up endpoint, clock), a `/security-review` in a separate context
prompted to refute, `/code-review` (`high` from stage 4), a one-line verdict in the ledger, one test sweep at the end.

## Dependency table

| Stage | Size | Startable now? | Waits on |
|---|---|---|---|
| 1 Authority unification, inventory, handler classification | 7-10 d | **Yes — in progress on `feat/commerce-groundwork`** | — |
| 2 Tenant humans: TenantRole policy, self-serve tenant, client KYB | 10-12 d | No | `feat/oidc-provider` merged (step-up, `tenant_membership`, authorize-flow tenant creation; identity §11.2 notes no `prompt=create` path yet); commerce Phase 0b (self-serve tenants as rows) — coordinate |
| 3 Operator bounds and activity feed | 6-8 d | Feed + durable publish policy: **yes**. Key-mint refusal: needs stage 2 step-up | stage 1 |
| 4 Grants, read/draft delegation, epoch, kill switches | 9-11 d | No | stages 1-3 |
| 5 ApprovalBinding, client approval, dry-run | 12-15 d | No | stage 4; shared JCS test vectors from identity §13.1 |
| 6 Capped Transfer execution | 15-18 d | No | stage 5; legal review (OGAI spec §12) |
| 7 Delegate refunds | 5-7 d | No | stage 6; **commerce provides refunds and delegate hooks (commerce Phase 0b, §10.4)** |

Total ~64-81 days. Earliest demonstrable value: stage 1 (groundwork) and stage 3's feed.

## Stage 1 — Authority unification (delivery vehicle: `feat/commerce-groundwork`) · 7-10 days

Not re-planned here. The groundwork run delivers: a single resolver routing the owner-key path and the existing
child-credential path with **no behaviour change**; the three-lane authority inventory with an architecture test
(spec §4); a workflow-handler classification test (spec §8). This track accepts stage 1 when, in addition:
- [ ] The inventory includes every row in spec §4 (policy attributes, `GetActingTenantId` readers, storage predicates,
      `FiatRailProvider.cs:524`, `TenantManager.cs:279`) and catches `HasScope(variable)`.
- [ ] `GetActingTenantOrPrincipalTenantId` is refused as a resolver input by the test.
- [ ] The handler test classifies all handlers with default never-delegable and only `Transfer`/`Refund` as
      value-capped.
- [ ] `RequireVerifiedTenantAsync` added to `TransferNodeHandler` for the run's tenant.
- Flow tests: tenant A's key on checkout/payout/price-schedule for tenant B → 403, no row written; a Transfer run for a
  tenant without approved KYB → refused before any chain call; a new inline `HasScope(TenantProvision)` or a new
  unclassified handler turns the test red (mutation check); existing child-credential flows unchanged.

## Stage 2 — Tenant humans and self-serve tenants · 10-12 days

- [ ] TenantRole policy (identity §13.1) through the resolver: first-party login subject + active `tenant_membership`
      role for the named subject tenant.
- [ ] Tenant created as data from the authenticator's authorize flow; owner role to the human who completed KYB.
- [ ] Client-started Identomat KYB; status readable by the tenant.
- [ ] Step-up subject = `subjectTenant` + `requiredRole`; API keys and child credentials refused as step-up subjects.
- Flow tests: tenant API key attempting a step-up action → refused; `owner` without `finance_approver` cannot approve a
  refund above cap; owner recovery via a managing tenant → refused; operator path `POST /api/apikey/tenant` unchanged
  for operator-registered tenants.

## Stage 3 — Operator bounds and the activity feed · 6-8 days

- [ ] Hash-chained, append-only per-tenant activity feed from the unified audit record; export with chain verification;
      retention policy.
- [ ] Operator actions on a tenant's resources projected into its feed.
- [ ] `ActionPublishApprovalPolicy` persisted and audited (per node, not per replica).
- [ ] Minting `tenant:provision` for an existing self-serve tenant refused without that owner's step-up (after stage 2).
- Flow tests: operator mints a key for a self-serve tenant without step-up → refused; with step-up → succeeds and shows
  in the feed; tampering with a feed row → export verification fails; policy toggle survives restart and is audited.

## Stage 4 — Grants and read/draft delegation · 9-11 days

- [ ] `ManagerGrant`, `ManagerCeiling`, `RelatedPartyDeclaration` per spec §5; issue/renew (owner step-up, ≤90 d),
      revoke, relinquish (with in-flight notice rule), epoch.
- [ ] Resolver returns `Delegate(ManagerGrant)`; scopes `workflow:read`, `workflow:draft`, `kyb:assist`; agent principals.
- [ ] Manager principals never issued `act_as_tenant` (issuance + admission refusal).
- [ ] Client kill switch and node kill switch per manager tenant.
- [ ] Real `ICommerceActingAuthority` backed by the resolver.
- Flow tests: manager with a grant from client A reads client B → refused; revoked grant → next request refused; day-91
  grant (clock fake) → refused; agent beyond read/draft → refused; manager member requesting a child credential →
  refused; node kill switch → every client of that manager refused next request, shown in each feed.

## Stage 5 — ApprovalBinding, approval, dry-run · 12-15 days

- [ ] Binding detail and digest per spec §6 (JCS + SHA3-256, shared vectors, 50 lines / 64 KiB limit).
- [ ] `workflow:publish-request` → pending approval → client owner approves on device → `WorkflowApproval`.
- [ ] Delegate refused on `ExecuteNodeAsync`, fork, re-run-from-node; `ExpectedPublishedHash` mandatory for delegates.
- [ ] Un-approvable node types refused at approval.
- [ ] Mandatory dry-run shown before approval; no side effects.
- Flow tests: **delegate single-node-executes an approved workflow's Transfer node → refused**; workflow edited after
  approval → parked; payee's account changed after approval → fingerprint mismatch → parked; bound parameter outside
  allow-list → parked; workflow with a value step reading a manager-written holon → approval refused; manager-as-payee
  or declared related party → refused; approval relayed without client device proof → refused.

## Stage 6 — Capped Transfer execution · 15-18 days

- [ ] Reservation rows in the admission transaction keyed (grant, window), (approval, window), (manager, window); UTC
      day + rolling 24h; bounded retry; release on failure/compensation; parked steps count.
- [ ] Transfer handler checks per spec §7; breach parks with expiry min(step, grant).
- [ ] Timers/resumed runs re-resolve at fire time; revoked → `Cancelled` + compensation runs; renewal does not revive.
- Flow tests: run within caps executes without prompting; crossing UTC-day cap → parked; split across midnight caught by
  rolling 24h; two replicas, N concurrent runs → total never exceeds cap; manager ceiling across two clients → second
  parks; timer firing after revocation → no chain call, compensation runs.
- Gate: security review + code review high + legal review + owner sign-off; flag off by default.

## Stage 7 — Delegate refunds · 5-7 days

Starts only when commerce ships refunds and its delegate hooks (commerce Phase 0b, spec §10.4).
- [ ] `Refund` value-capped via `limits.refundCap` (cumulative, rolling window, per order); above cap → client step-up.
- Flow tests: refund under cap alone → ok; 10 × (cap−1) → cumulative cap parks; unset cap → every delegate refund parks.

## Cross-track sync

- identity-tenancy §12.1 mirrors spec §5 as canonical; any field change here is made there in the same change.
- Commerce rev 2 is consistent: money approvals (payout batches, refunds above cap) need `finance_approver`;
  configuration and trust changes need `owner`. A lost dispute, for any reason, puts both Stripe dispute fees on the
  seller (relevant to stage 7: a delegate refund never shifts dispute fees).
- Commerce follow-on `commerce-delegated-admin` consumes spec §5 and the agency-console token rules in the OGAI spec.

## Review ledger

| Stage | Security review | Code review | Verdict |
|---|---|---|---|
| draft rev 1 | adversarial sweep 2026-11-28 | — | RETHINK |
| draft rev 2 | — | — | revised per sweep; awaiting re-review |
