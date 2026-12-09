# Services/StepUp: device-signed approvals

Design: `docs/design/oidc-provider.md` §3; wire contract: `azoa-authenticator/packages/protocol/src` (`envelope.ts`, `verify.ts`, `encoding.ts`).

## §wire
- `StepUpCanonicalJson` is a hand-written byte-exact port of `canonicalJson` (UTF-16 ordinal key order, safe integers only, `JSON.stringify` escaping with lowercase `\u00xx`). Never swap it for a System.Text.Json encoder; the signed bytes would differ. (Helpers/CanonicalJson is a different, application-intent encoding.)
- The node persists `request_canonical` (`AZOA-APPROVE-v2` with `keySetDigest` and client `audience` when minted for an enrolled device; `AZOA-APPROVE-v1` stays backward-compatible in `ApprovalVerifier`) at creation and verifies against those exact bytes in cheapest-first suite order (`ES256` before `ML-DSA-65` before `CURZI-8889-A`). `GET /api/stepup/approvals/{id}` returns `{requestCanonical, signatures, keySetDigest}` so relying parties can verify composite PQC proofs directly without losing `ML-DSA-65`.
- `ApprovalVerifier` mirrors `verifyApproval` failure codes 1:1; HTTP mapping is in `Controllers/StepUp/StepUpApprovalsController.cs` (`StepUpHttp`): 404 unknown, 409 decided, 410 expired, 422 verification.
- SHA3-256 and ML-DSA-65 use BouncyCastle (`extern alias BCCrypto2`); ES256 uses `ECDsa` with BC only to decompress/validate the point, and refuses high-S to agree with noble.

## §enrolment
- The only route that mints an enrolment token is `FirstPartyLogin` plus fresh `auth_time` and exact `auth_cut`. A person with a usable device gets a pending `device.enrol` approval carrying the token fingerprint; the token is redeemable only after that approval is `approved` (spent first, then the token CAS).
- Device token = `{deviceId}.{secret}` so one header (`X-Azoa-Device-Token`) addresses and authenticates; only its `OpaqueTokenDigest` is stored.
- Removal is delayed (`StepUp:RemovalDelay`, 72 h); a device in `removal_pending` still approves until it takes effect.

## §guard
`IStepUpGuard` is for AZOA's own money routes and runs after `IRealValueKycGate`. Mode `Off` or an action outside `StepUp:RequiredActions` allows; no device fails closed; every field of the requirement must equal the stored approval, then `approved -> consumed` is a single CAS. Call sites are out of this lane.

## §webhook
`StepUpWebhookWorker` sends an ES256 JWS (`typ azoa-webhook+jwt`, key purpose `webhook`) through the consent webhook's SSRF guard and HTTP client, gated by `Webhooks:Enabled`. The outbox row is unique per approval; polling stays the source of truth.

## §oidc-seam
`StepUpOidcBridge.cs` is the only file that touches oidc-core types (`OidcClient`, `OidcPairwiseSubject`, `IOidcSigningKeyService`). Fix compile drift there.

## §tenant-and-digest
Every approval detail carries `tenant` (server-bound, always wins over relying-party detail; one Stripe platform account holds funds for many tenants). Client approvals use the client's tenant (a client with no tenant cannot request approvals); AZOA-level actions with no tenant (device enrolment, a hold with none) sign the explicit `platform` scope (`ApprovalEnvelope.PlatformTenant`). `StepUpRequirement.Tenant` is required and the guard re-derives the SHA3-256 digest from the requirement (`StepUpGuard.TryDeriveDigest`) and compares tenant, digest and the old fields before the single-use CAS; a swapped tenant or detail is `Refused`. Limits: at most 50 `lines` and 64 KiB canonical detail, else `DetailRejected` (`STEP_UP_DETAIL_REJECTED`), never truncated; split as `batchId#1/3`. An allowed result returns the digest so the caller can re-derive it from what it is about to execute. Role checks for the signer ("owner", "finance_approver" at decision time) are deferred: `Helpers/TenantAuthorityResolver.ResolveRoleAsync` exists, the guard does not call it yet.

## §hold-call-sites
`HoldCommandsController` guards `hold.start`, `hold.accept` and `hold.cancel` (required only when listed in `StepUp:RequiredActions`). The signed detail is rebuilt in the controller from the hold itself: Start from the intent, Accept/Cancel from the stored command (`commands.GetAsync`, never the request body). The approval travels in `X-Azoa-StepUp-Approval`; refusals are 403 `STEP_UP_REQUIRED`. The guard runs before the command service (and so before its KYC gate): a person without KYC may be asked for a device approval first. A guarded retry with the same request key after the approval was consumed gets `Refused`; recover through `reconcile-request`, not by re-posting. Not yet guarded: payout release, lot close, handover confirm (their controllers are in other lanes).

## §vectors
`tests/AZOA.WebAPI.IntegrationTests/StepUp/Vectors/approval-vectors.json` is emitted by the real authenticator code (`emit-vectors.mts`, run with `npx tsx` from the authenticator checkout) and read by both the C# StepUp tests and `sdk/azoa-wallet/tests/auth/canonical-vectors.test.ts`. The C# encoder is deliberately stricter than JS on number spellings (`-0`, `1e2`, `1.0` are rejected, JS would fold them to safe integers); vectors only use unambiguous spellings. Includes tenant-swap envelopes that must fail with `DIGEST_MISMATCH` and `BAD_SIGNATURE`.
