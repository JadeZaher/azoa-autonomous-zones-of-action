---
type: doc
scope: Services/OperatorAttestation
---

# Services/OperatorAttestation - testing-only operator-attested KYC/KYB

A node operator can mark a user identity-verified (KYC) or a tenant business-verified (KYB) without the vendor, so a
partner tenant can be exercised end to end before the vendor is connected. It is a testing tool and must be unusable
where real value moves.

## Design

- State is separate from vendor state: `operator_verification_attestation` (one row per kind+subject, id
  `{kyc|kyb}_{guid N}`) and the append-only `operator_verification_attestation_audit`. Vendor rows
  (`kyc_submission`, `kyb_verification`) are never read-modified by an attestation, so withdrawing returns the subject to
  exactly its vendor state and a vendor verdict can neither be replaced nor downgraded. Source is always
  `operator-attested`.
- Gates consult the attestation only AFTER the vendor evidence fails: `KycGateService.RequireCoreAsync` /
  `GetKycStatusCoreAsync` and `KybGate.RequireVerifiedTenantAsync`. The KYC check runs before provider selection is
  resolved, so an attested member passes the value gates for a tenant with no KYC provider selection.
- Partner reads: `TenantCustodialAccountStatusResponse.Verification`, `KybStatusResponse.Source/AttestedInTestPosture`,
  `KycStatusSummaryResponse.Source/AttestedInTestPosture`. `VerificationVerdictBuilder` builds the custodial verdict.

## Posture

`OperatorAttestationPosture.Evaluate(IConfiguration)` is the one predicate, used to create AND to honour. Not allowed when
any of: `Blockchain:Bridge:RealValueEnabled`, `Fiat:Enabled` with `Fiat:Environment=live`, or (when not
`BlockchainProviderFactory.IsSimulated`) mainnet as the default network or any chain with an enabled mainnet that names a
node, or a configured `Commerce:Stripe:Live:RestrictedKey` (presence only; the value is never read into a variable or logged).
Otherwise allowed when simulated or the default network is Devnet/Testnet. Unreadable configuration is not allowed.
`IOperatorAttestationReader.ReadAsync` re-evaluates per call, so flipping the node live strands every attestation with no
sweep; expiry is also checked at read time.

## AML (§aml)

An attestation never masks an AML/sanctions hold. `AmlHoldGuard.HasHoldAsync` reports a hold when any screening lineage of
the subject (in the tenant scope and the node scope) is not effectively NO_HIT; an unreadable, truncated or missing-store
ledger is a hold. In `KycGateService` a vendor-approved current identity is decided by its AML answer alone (the attestation
is not consulted); with no approved vendor identity the attestation is honoured only without a hold, for the gate and for the
status read. `TenantCustodialAccountManager` runs the hold guard for an attested member and, on a hold, reads the member as
`UNDER_REVIEW` (not ready, `attestedInTestPosture` false). KYB has no AML/sanctions hold concept in this node, so none is applied.

## Settings

| Key | Default | Meaning |
|---|---|---|
| `Kyc:OperatorAttestation:Enabled` | `false` | off: routes answer 404 and no attestation is honoured |
| `Kyc:OperatorAttestation:DefaultLifetimeDays` | 30 | applied when `expiresAt` is omitted |
| `Kyc:OperatorAttestation:MaxLifetimeDays` | 90 | upper bound for `expiresAt` |

## Routes (`OperatorVerificationAttestationController`)

When `Enabled` is false every route answers 404 EXCEPT withdrawal (`DELETE`), which stays available (operator, recent login and
`kyc.decide` still required) so a live row cannot revive on re-enable. A refusal on a disabled feature is not audited (no rows
for arbitrary ids); refusals with the feature enabled are.

Operator sessions only (`NodeOperatorSession`; writes `RecentNodeOperatorSession`, financial limiter). Node admins need
`kyc.decide` (writes), `kyc.read` (reads) or `audit.read` (audit) through `NodeAdminRoutePermissions`.

`POST|DELETE|GET /api/operator/users/{userId}/kyc-attestation`, `POST|DELETE|GET /api/operator/tenants/{tenantId}/kyb-attestation`,
`GET /api/operator/verification-attestations?kind=`, `GET /api/operator/verification-attestations/audit?kind=&subjectId=&limit=`.
Body: `{ reason (1-500), expiresAt?, expectedVersion? }`; DELETE takes `{ reason, expectedVersion? }`.

Refusals (all audited with actor, subject, reason, expiry and the posture label): disabled (404), real-value posture (403),
bad reason/expiry (400), operator identity (403), unknown subject (404), tenant suspended or without an active
`tenant:provision` key (409), version conflict (409). The state change and its audit row commit in one transaction.

## Deferred

- Withdrawal does not report the subject's vendor state; it says the subject reverts to whatever vendor result it holds.
- An attestation overrides a vendor REJECTED or expired verdict for the gate (operator intent), never an APPROVED one and never an AML hold.
- Production-environment refusal is not added: the posture rule is configuration-based by design.
