# Services/StepUp: device-signed approvals

Design: `docs/design/oidc-provider.md` §3; wire contract: `azoa-authenticator/packages/protocol/src` (`envelope.ts`, `verify.ts`, `encoding.ts`).

## §wire
- `StepUpCanonicalJson` is a hand-written byte-exact port of `canonicalJson` (UTF-16 ordinal key order, safe integers only, `JSON.stringify` escaping with lowercase `\u00xx`). Never swap it for a System.Text.Json encoder; the signed bytes would differ. (Helpers/CanonicalJson is a different, application-intent encoding.)
- The node persists `request_canonical` at creation and verifies against those exact bytes. The device contributes signatures only.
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
