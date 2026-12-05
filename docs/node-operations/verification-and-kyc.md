---
type: doc
scope: docs/node-operations
---

# Verification and KYC

A member needs current verification before value paths (wallet generation, allocation, exchange, holds, token creation, NFT mint,
deployments, value-weighted votes) open. There are three sources of verification; the gate checks them in this order
(`Services/PlatformInvitations/AGENTS.md` §gate; `Services/OperatorAttestation/AGENTS.md` §Design).

| Order | Source | Who grants | Honoured when | Revoke |
|---|---|---|---|---|
| 1 | Vendor KYC (Identomat on this node, `Kyc__Provider=identomat`) | the member, through the hosted vendor session | a current, policy-bound approval AND an AML answer of `NO_HIT`; a hit, manual review, truncated list, store error or missing screening all deny | approval revocation (`Services/Kyc/AGENTS.md` §approval-revocation) |
| 2 | Operator attestation (testing only) | operator with `kyc.decide`, `POST /api/operator/users/{userId}/kyc-attestation` | `Kyc__OperatorAttestation__Enabled=true`, posture allows it, not expired, no AML hold | `DELETE` same route (stays available even when disabled) |
| 3 | Invite attestation | a **verified** dapp-builder invitation | any posture, unless an AML hold or the latest decisive vendor verdict is REJECTED | `POST /api/operator/users/{userId}/invite-attestation/revoke` |

Facts per source:

- **Vendor.** `Services/Kyc/AGENTS.md` "Value-access decision": identity says who, AML says whether sanctioned; both must be clean. The refusal
  text is the same sentence for every refusal (no tipping off). A production-class host rejects `manual`/`mock`/`unavailable`
  providers at boot, and `GuardStartup` rejects them outside Local/Test/CI/Testnet/Development/IntegrationTest, which includes Staging
  (`Services/Kyc/KycRuntimeSafety.cs:72`).
- **Operator attestation.** Default lifetime 30 days, max 90 (`Services/OperatorAttestation/AGENTS.md` §Settings). The posture predicate
  refuses to create or honour it when `Blockchain:Bridge:RealValueEnabled`, Fiat `live`, mainnet as default network, or a live Stripe key
  is present; it is re-evaluated on every read, so flipping live strands every attestation with no sweep (§Posture). It overrides a vendor
  REJECTED or expired verdict, never an APPROVED one and never an AML hold (§Deferred). It is a **test tool**: use it to exercise tenants
  and members before the vendor path is exercised, not as a standing substitute.
- **Invite attestation.** Separate row (`platform_invite_attestation`, id = user id). `User.IsVerified` is never set by it. The status
  summary's `isVerified` is the value gate's verdict; when the gate refuses it says a neutral `status: "IN_REVIEW"` with no source
  or reason (no tipping-off). Operators read the reason at `GET /api/operator/users/{userId}/verification-diagnosis`. Keyed by
  user, so it covers every tenant lineage (`§gate`).

## AML hold

An AML or sanctions hold blocks vendor-approved members by AML answer alone, and blocks both attestation sources. `AmlHoldGuard.HasHoldAsync`
reports a hold when any screening lineage of the subject is not effectively `NO_HIT`; an unreadable ledger is a hold
(`Services/OperatorAttestation/AGENTS.md` §AML). Operator decisions on AML reviews need `kyc.decide`
(`POST api/operator/kyc/aml-reviews/{userid}/decision`, `NodeAdminRoutePermissions.cs:59`). Operators never decide a hold through an invitation.

## The decisive-verdict rule

The invite attestation is usable only while the user's newest **decisive** vendor verdict (APPROVED or REJECTED by stored status, same
tenant lineage) is not REJECTED (`PlatformInvitationService.IsUsableAsync`, `Services/PlatformInvitations/AGENTS.md` §token-logging).
A newer PENDING or abandoned attempt, or an expiry mapping, must not lift a rejection. Any code that grants verification must consult the
latest *decisive* verdict, never the latest row.

## Exempt mint paths (owner decision pending)

`POST /api/wallet/generate` requires current KYC. Two server-driven mints do not: tenant allocation `GenerateWalletAsync`
(`Managers/AllocationManager.cs`) and token-mint `BootstrapWalletAsync` (`Managers/FungibleTokenManager.cs`)
(`Services/Custody/AGENTS.md` "KYC coverage of custodial minting"). Tracked in [known-gaps.md](known-gaps.md).

## Checks

1. Read the state: `GET /api/operator/users/{userId}/kyc-attestation` and `GET /api/operator/verification-attestations` (permission `kyc.read`);
   audit rows via `GET /api/operator/verification-attestations/audit` (`audit.read`).
2. A member's own view: `GET /api/kyc/status/summary` returns a `source` field (`invitation` for an invite attestation; other values unverified).

**Verify:** after granting or revoking, a value path for that member opens or refuses accordingly, and `azoa-node audit tail --limit 10` shows the
grant or revoke row with the acting admin.
