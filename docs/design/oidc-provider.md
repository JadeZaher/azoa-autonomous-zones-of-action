---
type: design
status: build-plan
date: 2026-11-28
source: C:\Users\atooz\Programming\azoa-authenticator\docs\design\identity-tenancy.md (§6, §8 decisions, §11 constraints are fixed)
---

# AZOA OIDC provider and step-up approvals: build plan

Five lanes build this in parallel: `oidc-core`, `step-up`, `frontend`, `sdk-auth`, `tests`. Each lane writes only inside its folders (§8). Anything else is in §9 "Out of lane". Nothing here was built or run; `file:line` cites were read from the tree at this commit.

Binding rules for every lane (root `AGENTS.md`): typed Surreal access (`SurrealQuery<T>.Key`, `SurrealWriter`, typed conditional-mutation builders; raw `SurrealQuery.Of` only for a multi-statement atomic transaction, with `// raw: <invariant>`); role-first layout, folder = namespace; `IDE0005` unused usings are build errors; implementations use `/// <inheritdoc/>`; expected failures are typed `AZOAResult`, unexpected exceptions bubble. Each lane adds a terse `AGENTS.md` in its own folder for the "why".

## 1. What exists and must be reused

| Area | Where | Reuse / constraint |
|---|---|---|
| Login JWT mint | `Services/Auth/UserLoginTokenIssuer.cs:60-104`. HS256 with `Jwt:Key` (`:65-68`), `token_use=login` (`:83`), `auth_time` (`:84-87`), `auth_cut` (`:92`). | Stays the AZOA-session credential. OIDC never uses `Jwt:Key`. The authorize-complete endpoint is authenticated by this token. |
| Claim names | `Core/AzoaClaims.cs:20,27,32,44`: `token_use`, `login`, `child`, `auth_time`. | OIDC adds its own constants in `Services/Oidc/OidcClaims.cs`; `Core/` is out of lane. |
| JWT bearer + gates | `Program.cs:184-197` (symmetric validation), `:209-221` (`OnTokenValidated`: node-admin branch, then `DelegatedChildCredentialGate`). | Edit point for the OIDC belt-and-braces rejection (§2.9). |
| Policy `FirstPartyLogin` | `Program.cs:492-507`: `token_use=login`, no acting tenant, not API key. | Guards every session-bound OIDC and step-up route. Rejects child tokens and API keys. |
| Federated sign-in (we are the *relying party* there) | `Controllers/ExternalAuthController.cs:37-38` (`auth/oauth`), `Start :75-109`, rate limiter `"financial"`. | Not modified. Copy its `SafeReturnTo` idea; our OP is a different surface. |
| Consent | `Controllers/ConsentController.cs:13-14` (`api/user/consent`, `FirstPartyLogin`), `Revoke :55`, `List :63`. `ConsentGrant` POCO `Persistence/SurrealDb/Models/ConsentGrant.cs:22`. | "Leave site" revokes grants through the same service `Revoke` calls (read `Services/Consent/AGENTS.md`). `consent_grant` is not replaced by membership (§6.5). |
| Tenant | `Managers/TenantManager.cs:37` (`ProvisionChildAsync`), `:71-73,154-157` (claim clears `OwnerTenantId`, "no tenant authority is implied"), `:287-289` (owner-may-act removed). `Models/User.cs:19,28` (`IsVerified`, `OwnerTenantId`). | `OwnerTenantId != null` means shell: never emit email, never complete OIDC authorize for a shell. |
| Hosted sessions | `Persistence/SurrealDb/Models/HostedSession.cs:27`, `Services/HostedSessions/*`. | Separate trust path (decision 4). Nothing in OIDC reads or writes `hosted_session`. |
| Member handoff | `Services/Auth/MemberHandoffService.cs:17,125` (`DecideAsync`; compares `auth_cut`). | Pattern for "fresh login required". Step-up enrolment copies the `auth_time`/`auth_cut` freshness check. |
| Key rotation | `Controllers/KeyRotationController.cs:20-21,44-49` (`Operator` + `RecentNodeOperatorSession`). | Policy pair copied for OIDC admin routes. That controller (custody keys) is untouched. |
| Holds | `Controllers/HoldCommandsController.cs:47` (`Start`), `:88` (`Accept`), `:145` (`Cancel`), all `financial` limited. | First call sites for `IStepUpGuard` (§9). |
| KYC/AML | `Services/Kyc/KycScreeningSources.cs:134-204` (`KycAmlStreams.Effective :162`, `IsClear :204`); `KycGateService.cs:113`; `IRealValueKycGate` registered at `Program.cs:1745`. | Step-up guard does not replace KYC. It runs in addition to `IRealValueKycGate`, never re-registers it. OIDC tokens carry no KYC data at launch (§10 Deferred). |
| Credential-free endpoints | `Services/AGENTS.md` §Credential-free public endpoints: `[AllowAnonymous]` + `[CredentialFreePublicEndpoint]` + IP limiter + named CORS. | Used for discovery, JWKS, token, device-token routes. |
| Opaque token digest | `Helpers/OpaqueTokenDigest` (`Services/Auth/AGENTS.md` §claim-invites): `Compute`, constant-time `Matches`. | Codes, device tokens, enrolment tokens are stored only as digests. |
| Single-use consume pattern | `Providers/Stores/Surreal/SurrealOAuthExchangeCodeStore.cs` | Copy its typed single-use consume for `oidc_authorization_code`. |
| Program.cs order | `AGENTS.md` "Program.cs registration order"; auth block `:1005-1043` (`IUserLoginTokenIssuer` at `:1036-1037`); fiat chain `:1822-1836`; `UseAuthentication :2099`. | §2.10. |
| Crypto packages | `AZOA.WebAPI.csproj:57` `BouncyCastle.Cryptography 2.6.2 Aliases="BCCrypto2"` (needs `extern alias BCCrypto2;`, as in `tests/.../Ed25519SignatureVerifierTests.cs`). No ML-DSA, no `NSec`, no JOSE package. `Microsoft.IdentityModel.Tokens` arrives via JwtBearer (`:39`). | §3.2. |

## 2. Lane oidc-core

Folders: `Services/Oidc/`, `Controllers/Oidc/` (namespace `AZOA.WebAPI.Controllers.Oidc`), `Models/Oidc/` (namespace `AZOA.WebAPI.Models.Oidc`), `Program.cs`, `appsettings*.json`. Owns the `Oidc` and `StepUp` config sections and both registrations.

### 2.1 Protocol surface (routes)

Anonymous, credential-free, IP-rate-limited (`financial`), `Cache-Control: no-store` except discovery/JWKS (`public, max-age=300`):

| Route | Controller | Notes |
|---|---|---|
| `GET ~/.well-known/openid-configuration` | `OidcDiscoveryController` | `issuer`, endpoints, `response_types_supported:["code"]`, `grant_types_supported:["authorization_code"]`, `code_challenge_methods_supported:["S256"]`, `id_token_signing_alg_values_supported:["ES256"]`, `subject_types_supported:["pairwise"]`, `scopes_supported:["openid","email","profile","azoa"]`, `claims_supported`, `prompt_values_supported:["login","create","consent"]`, `token_endpoint_auth_methods_supported:["none","client_secret_basic"]`, `end_session_endpoint`. |
| `GET ~/.well-known/jwks.json` | same | Public JWKs of `active` and `retiring` keys for purposes `oidc` and `webhook`. |
| `GET connect/authorize` | `OidcAuthorizeController` | Validates, parks an `oidc_pending_request`, 302 to the frontend. See 2.2. |
| `GET connect/authorize/{requestId}` | same | Public subset for the login page: client display name, verified domain, `firstParty`, `prompt`. |
| `POST connect/token` | `OidcTokenController` | `application/x-www-form-urlencoded` only. |
| `GET,POST connect/userinfo` | `OidcUserInfoController` | Bearer `at+jwt`. |
| `GET,POST connect/endsession` | `OidcEndSessionController` | 2.6. |

`FirstPartyLogin` routes (`OidcAccountController`):

| Route | Purpose |
|---|---|
| `GET connect/authorize/{requestId}/context` | Per-user view: membership exists?, consent needed?, `azoa` scope offered?, tenant name. |
| `POST connect/authorize/{requestId}/complete` | Body `{ shareAzoaId?: bool, consent?: bool }`; returns `{ redirectUri }` (code + state). |
| `GET connect/account/memberships` | Sites, status, what each can see, `shareAzoaId`. |
| `PUT connect/account/memberships/{tenantId}/sharing` | Toggle `shareAzoaId`. |
| `DELETE connect/account/memberships/{tenantId}` | Leave site (2.7). |
| `POST connect/account/email-proof` / `POST connect/account/email-proof/confirm` | AZOA-run mailbox proof (2.5). |

Operator routes (`OidcAdminController`, class `[Authorize(Policy="Operator")]`, mutating actions add `RecentNodeOperatorSession`, as `KeyRotationController.cs:20-21,44-45`): `POST api/admin/oidc/keys/rotate`, `POST api/admin/oidc/clients` (register), `POST api/admin/oidc/clients/{clientId}/retire`, `GET api/admin/oidc/clients`. Client self-service registration is deferred.

### 2.2 Authorize design (no AZOA cookie; the frontend holds the login JWT)

1. `GET connect/authorize` validates in this order. A bad `client_id` or `redirect_uri` is **never** redirected to: 302 to frontend `/oidc/error?code=...`. Redirect URI match is `string.Equals(..., Ordinal)` against `oidc_client.redirect_uris`; no prefix, no wildcard; `https` required except loopback when `IHostEnvironment.IsDevelopment()`. `retired` client is refused.
2. After that, errors redirect with `error` + `state`: `response_type` must be exactly `code`; `code_challenge` required and `code_challenge_method` exactly `S256` (`plain` and absent are `invalid_request`); `scope` must contain `openid`; unknown scopes dropped; `nonce` required (we only serve browser clients); `prompt` tokens ⊆ `{login, create, consent}`, `create` is exclusive, `none` is `invalid_request`; `max_age`, `request`, `request_uri` ignored with `request_uri_parameter_supported:false`.
3. Persist `OidcPendingRequest` (`Kind="authorize"`, 10 min) holding the validated parameters. The frontend only ever sees `?request=<id>`.
4. `POST complete` (FirstPartyLogin): load request by id (single `Key` lookup); reject if expired, or if the user is a shell (`OwnerTenantId != null`) or inactive; if `prompt` has `login`, require the token's `auth_time` ≥ request `CreatedAt`; if first membership or `prompt` has `consent` or membership was `left`, require `consent:true` in the body (the server computes `consentRequired`, the body cannot waive it). Then upsert membership (2.7), upsert `oidc_client_consent` (2.4), mint the code (60 s, digest-stored, bound to client, redirect URI, challenge, nonce, scope, `auth_time`, share-azoa flag), delete the pending request, return the redirect URL.

### 2.3 Token, ID token, userinfo, signing keys

- `POST connect/token`: `grant_type=authorization_code` only. Public clients (`token_endpoint_auth_method=none`) authenticate by PKCE alone; confidential ones also `client_secret_basic` (secret stored as `OpaqueTokenDigest`). Consume the code with a single-use CAS (`consumed_at = NONE`); wrong verifier, wrong redirect, expired, or client mismatch all answer `invalid_grant`. **Replay** (code already consumed) answers `invalid_grant` and marks the first exchange's access-token `jti` revoked (`oidc_authorization_code.access_jti`, `revoked_at`).
- Response: `access_token` (ES256 JWT, header `typ:"at+jwt"`, `token_use:"oidc_access"`, `iss`, `sub` pairwise, `aud` = `{issuer}/connect/userinfo`, `client_id`, `scope`, `jti`, `exp` +10 min), `id_token`, `token_type:"Bearer"`, `expires_in`. No refresh token in v1.
- ID token (`typ:"JWT"`, `token_use:"oidc_id"`, +5 min): `iss`, `sub`, `aud=client_id`, `azp=client_id`, `iat`, `exp`, `nonce`, `auth_time`, `at_hash`; conditional `email`, `email_verified`, `azoa_id`.
- `userinfo` returns the same claim set (minus `nonce`). It requires: signature + `typ` + `token_use=oidc_access` + `aud`; client not retired; membership `active` for tenant-linked clients; consent not revoked; `jti` not revoked. A revoked state answers `401 invalid_token` with an identical body whether or not the person exists (§6.1 last bullet).
- **Signing keys** (`IOidcSigningKeyService`): ES256 only, P-256 via `System.Security.Cryptography.ECDsa`, separate rows per purpose (`oidc` for ID and access tokens, `webhook` for step-up webhooks). Private key stored only as DataProtection ciphertext (`IDataProtectionProvider.CreateProtector("azoa.oidc.signing-key.v1")`, the posture `member_handoff` uses), `kid` = base64url(SHA-256 of the canonical public JWK). States `active` → `retiring` → `retired`. `OidcKeyRotationWorker` (`IHostedService`) rotates every `Oidc:KeyRotationInterval` (default 30 d); the retiring key stays in JWKS for `max(access lifetime) + clock skew` then retires. First boot generates keys when none exist. `Jwt:Key` is never read by any OIDC class.

### 2.4 Pairwise `sub`, `azoa_id`, consent

- `sub = base64url(HMAC-SHA256(key, "azoa-pairwise-v1|" + clientId + "|" + userId:N))` where `key` = HKDF of `Oidc:PairwiseSecret`. Persist `OidcPairwiseSubject{ClientId, Sub, UserId, Version}` (unique `(client_id, sub)`) so step-up and leave-site can reverse-map. Rotating the secret is a migration (`Version`), not a config change.
- `azoa_id = user.Id.ToString("N")`. Emitted only when scope `azoa` is requested **and** (client `FirstParty` **or** `oidc_client_consent.ShareAzoaId` is true for this user+client). First-party clients (glitxz, NEOS, ArdaNova, OverseasGenAI) are flagged by the operator at registration. Otherwise the claim is silently absent, never an error.
- `oidc_client_consent` is keyed by hash(user, client); revoked via account page.

### 2.5 Email rules (§6.1)

`email` and `email_verified=true` are emitted **together or not at all**, only when all hold: scope `email`; user not a shell; an `oidc_email_proof` row exists whose `email_digest` equals the digest of the user's *current* `User.Email` (so a later email change drops the claim) and `method="azoa-mailbox"`. `User.IsVerified` (`Models/User.cs:19`) is **not** trusted: its provenance is unconfirmed. Proof is issued by `OidcEmailProofService` (`start` mails a code through `IOutboundEmailSender`, `confirm` writes the row; code stored as digest, 15 min, 5 attempts). In Staging the sender is a stub (`Services/Auth/AGENTS.md` §Member handoff), so email claims are legitimately absent there.

### 2.6 End-session

`id_token_hint` is verified (signature, `iss`, `aud`; **expiry ignored**, per RP-initiated logout). `post_logout_redirect_uri` must exact-match `oidc_client.post_logout_redirect_uris`, else no redirect, show the frontend `/oidc/logout` page with no onward link. Valid requests park an `oidc_pending_request` (`Kind="end_session"`) and 302 to `/oidc/logout?request=`; the page clears the frontend session, then calls `POST connect/endsession/{requestId}/complete` (anonymous, single-use) for the final redirect with `state`.

### 2.7 Memberships

`TenantProfile` (`tenant_profile`, id = tenant user id, 1:1) and `TenantMembership` (`tenant_membership`, unique `(tenant_id, user_id)`, status `active|left|ended_by_site`). Created at first `complete` for a client with a `TenantId`. Leave site: in one operation set membership `left`, revoke that tenant's `consent_grant` rows through the consent lifecycle service (same path as `ConsentController.Revoke :55`), revoke `oidc_client_consent`, and mark that user's outstanding `access_jti`s revoked. Re-joining forces the consent screen. `ended_by_site` and tenant exit: `IOidcMembershipService.RetireTenantAsync` ends every membership and retires its clients; retired client ids and redirect hosts are inserted into `oidc_retired_host` (unique) and refused at registration forever (§6.6). DNS verification of redirect domains is recorded by the operator at registration (`dns_verified_at`), not automated in v1.

### 2.8 POCOs (all new tables; list for the schema-regeneration pass)

Attribute pattern: copy `HostedSession.cs:11-35` (`[SurrealTable]`, `[Slice("identity")]`, `[Index]`, `[Required]`, `[Inside]`, `[References]`). All tables are new, so plain `[Default]` is allowed (`Persistence/SurrealDb/AGENTS.md` §old-row-rule applies to existing tables only). None may be added to `SearchableEntityType`, `HolonQueryRequest`, or the MCP table allow-list.

`OidcClient` (`oidc_client`), `OidcPendingRequest` (`oidc_pending_request`), `OidcAuthorizationCode` (`oidc_authorization_code`), `OidcPairwiseSubject` (`oidc_pairwise_subject`), `OidcClientConsent` (`oidc_client_consent`), `OidcSigningKey` (`oidc_signing_key`), `OidcEmailProof` (`oidc_email_proof`), `OidcRetiredHost` (`oidc_retired_host`), `TenantProfile` (`tenant_profile`), `TenantMembership` (`tenant_membership`). `OidcClient` also carries `StepUpWebhookUrl` (`option<string>`, https) used by §3.

### 2.9 Token separation (both directions, enforced twice)

- OIDC tokens are ES256 with `kid`; the default scheme (`Program.cs:184-197`) validates HS256 against `Jwt:Key`, so they fail signature validation. Defence in depth: add at the top of `OnTokenValidated` (`Program.cs:209-211`) `if (OidcClaims.IsOidcToken(principal)) { context.Fail("OIDC tokens are not accepted here."); return; }` (reads `token_use ∈ {oidc_access, oidc_id}`).
- Reverse: `OidcTokenValidator` (used only by userinfo and end-session) pins `ValidAlgorithms=[ES256]`, `ValidTypes=["at+jwt"]` / `["JWT"]`, keys from `IOidcSigningKeyService` only. A login JWT (HS256, `token_use=login`) fails it. Hosted-session artefacts are provider session ids and callback digests, not bearer tokens, and are never passed to `OidcTokenValidator`.
- `complete` and all account routes are `FirstPartyLogin`, which already refuses `token_use=child`.

### 2.10 Program.cs edits (all in place, none at end of file)

1. `Program.cs:174-177` block: after `Configure<ExternalAuthOptions>` add `OidcRuntimeSafety.GuardStartup(builder.Environment, builder.Configuration)` (Staging/Production require `Oidc:Issuer` https, `Oidc:PairwiseSecret` ≥ 32 bytes, `Oidc:FrontendBaseUrl`; mirrors `ExternalAuthRuntimeSafety`).
2. `OnTokenValidated` (`:209`): the §2.9 line, first statement.
3. Auth domain block, immediately after `IUserLoginTokenIssuer` registration (`:1036-1037`): `builder.Services.AddOidcProvider(builder.Configuration);` then `builder.Services.AddStepUpApprovals(builder.Configuration);`. Both are extension methods (`Services/Oidc/OidcRegistration.cs`, `Services/StepUp/StepUpRegistration.cs`, lane step-up writes the latter and oidc-core only the call). They register options, stores, services, `OidcKeyRotationWorker`, `StepUpWebhookWorker`, and the `OidcCorsPolicyProvider` (allows an origin only when it is the origin of an active client's redirect URI; discovery/JWKS use an open credential-free policy like `NodeTransparency`).
4. Neither extension touches `IRealValueKycGate`, `AddFiatOnRamp` … `AddReversalRiskValueGate` (`:1745`, `:1822-1836`). Both sit before them in file order and depend on nothing in that chain, so the wrapper-bypass rule in `AGENTS.md` item 2 stays intact. Run `scripts/round4/merge-check.mjs` after.
5. `appsettings.json`: sections `Oidc` (`Issuer`, `FrontendBaseUrl`, `CodeLifetime 00:01:00`, `AccessTokenLifetime 00:10:00`, `IdTokenLifetime 00:05:00`, `PendingRequestLifetime 00:10:00`, `KeyRotationInterval 30.00:00:00`, `KeyOverlap 00:15:00`; **no** `PairwiseSecret` committed) and `StepUp` (`Mode` `Enforce|Off`, `ApprovalTtl 00:02:00`, `RequiredActions: []`). `appsettings.Development.json`: dev issuer, a dev pairwise secret, `StepUp:Mode=Off`. Mind the TimeSpan grammar warning in `Services/Auth/AGENTS.md` (§claim-invites).

### 2.11 Class inventory (oidc-core)

`Services/Oidc/`: `OidcOptions`, `OidcRuntimeSafety`, `OidcClaims`, `OidcErrors`, `OidcRegistration`, `IOidcClientRegistry`/`OidcClientRegistry`, `IOidcAuthorizeService`/`OidcAuthorizeService`, `IOidcTokenService`/`OidcTokenService`, `IOidcUserInfoService`/`OidcUserInfoService`, `IOidcEndSessionService`/`OidcEndSessionService`, `IOidcSigningKeyService`/`OidcSigningKeyService`, `OidcKeyRotationWorker`, `OidcJwks`, `OidcTokenValidator`, `IPairwiseSubjectService`/`PairwiseSubjectService`, `OidcClaimsBuilder` (the §2.4/2.5 rules in one pure class), `IOidcMembershipService`/`OidcMembershipService`, `IOidcEmailProofService`/`OidcEmailProofService`, `OidcCorsPolicyProvider`, `Stores/IOidc*Store.cs` + `Stores/SurrealOidc*Store.cs`.
`Controllers/Oidc/`: `OidcDiscoveryController`, `OidcAuthorizeController`, `OidcTokenController`, `OidcUserInfoController`, `OidcEndSessionController`, `OidcAccountController`, `OidcAdminController`.
`Models/Oidc/`: the ten POCOs plus request/response DTOs (explicit allowlist projections; never return a POCO, `Controllers/AGENTS.md` §User responses).

## 3. Lane step-up

Folders: `Services/StepUp/`, `Controllers/StepUp/` (`AZOA.WebAPI.Controllers.StepUp`), `Models/StepUp/`. Registration method `AddStepUpApprovals(this IServiceCollection, IConfiguration)` in `Services/StepUp/StepUpRegistration.cs`.

### 3.1 Wire contract AZOA must reproduce (from `azoa-authenticator/packages/protocol/src`)

- `ApprovalRequest` fields (`envelope.ts:15-24`): `context="AZOA-APPROVE-v1"`, `requestId`, `issuer`, `subject`, `deviceId`, `action{kind, summary, detail, digest}`, `issuedAt`, `expiresAt` (unix seconds).
- `digest` = `"sha3-256:" + lowercase hex(SHA3-256(UTF-8(canonicalJson(detail))))` (`envelope.ts:37-39`). Signing payload = `UTF-8(canonicalJson(request))` (`envelope.ts:42-44`), identical for every suite.
- `canonicalJson` (`encoding.ts:2-16`): object keys sorted by UTF-16 code-unit order (`string.CompareOrdinal`, **not** culture), `undefined` dropped, arrays in order, numbers only safe integers (|n| ≤ 2^53−1) else error, strings as `JSON.stringify` writes them. Port it as a hand-written writer (`CanonicalJson.cs`): escape `"` `\\` and U+0000-001F (`\b \t \n \f \r`, others `\u00xx` **lowercase hex**), leave `/` and all non-ASCII unescaped. `System.Text.Json` encoders differ (uppercase hex, `<>&+` escaping), so they must not produce these bytes. Reject floats and duplicate keys in RP-supplied `detail`.
- Verification (`verify.ts:38-67`), port 1:1 with the same failure codes: context, expiry, digest recompute, required algorithms ⊆ enrolled, signature set equals enrolled keys exactly (no extra, no missing, no duplicates), each signature valid over the payload. `home-node-mock/src/homeNode.ts:130-137`: **the node verifies its own stored request**; the device only contributes signatures. Persist the canonical request string at creation (`step_up_approval.request_canonical`) and verify against those bytes, never a re-serialisation.
- Home-node status codes to mirror (`homeNode.ts:123-148`): 404 unknown, 409 already decided, 410 expired (and flip to `expired`), 422 verification failure with the reason as code.

### 3.2 Cryptography (decision)

- **SHA3-256 and ML-DSA-65: BouncyCastle `2.6.2`** (`AZOA.WebAPI.csproj:57`; `extern alias BCCrypto2;` per file). Reason: it is already referenced and works on every host. .NET 10's `System.Security.Cryptography.MLDsa` and `SHA3_256` depend on OS support (`MLDsa.IsSupported`, OpenSSL ≥ 3.5 / Windows PQC CNG); this dev machine is Windows build 22631, and the Railway image's OpenSSL is unconfirmed, so a platform-conditional verifier would fail closed on exactly the hosts we need. Use `Sha3Digest(256)` and BC's ML-DSA verifier with parameter set `ml_dsa_65` (pure mode, **empty context**, matching `@noble/post-quantum` `ml_dsa65.verify(sig, msg, pk)` default; public key 1952 bytes, signature 3309 bytes). If BC 2.6.2 lacks the ML-DSA types, the lane stops and reports it (do not add a package without the owner).
- **ES256: `System.Security.Cryptography.ECDsa`** P-256, signature = IEEE P1363 raw 64-byte `r||s`, SHA-256 over the payload (noble `p256.verify` with its default prehash and compact format). Public keys arrive base64url; accept 33-byte compressed (noble default) and 65-byte uncompressed; decompress compressed points with BC's `secp256r1` curve (`DecodePoint`) into `ECParameters`. Also reject high-S (`s > n/2`), because noble's default verify refuses high-S and the two verifiers must agree. Both points are confirmed only by the cross-implementation vector test (§7).
- Key-id and alg strings are exactly `ES256` and `ML-DSA-65`; policy `RequiredAlgorithms = ["ES256","ML-DSA-65"]` (`home-node-mock/src/main.ts:14`). A third `CURZI-8889-A` is out of scope.

### 3.3 Storage (`Models/StepUp/`, new tables)

`StepUpDevice` (`step_up_device`: id = device id, `UserId`, `Label`, `KeysJson` (array of `{alg,keyId,publicKey}`), `TokenDigest`, `State` `active|removal_pending|removed`, `RemovalEffectiveAt?`, `EnrolledAt`), `StepUpEnrolmentToken` (`step_up_enrolment_token`: id = token digest, `UserId`, `ExpiresAt`, `ConsumedAt?` CAS, `ApprovalId?`), `StepUpApproval` (`step_up_approval`: id = requestId, `UserId`, `DeviceId`, `RequesterKind` `client|azoa`, `ClientId?`, `TenantId?`, `ActionKind`, `ResourceType`, `ResourceId`, `AmountMinor?` string, `Currency?`, `RequestCanonical`, `Status` `pending|approved|rejected|expired|consumed`, `SignaturesJson?`, `IdempotencyDigest`, `IssuedAt`, `ExpiresAt`, `DecidedAt?`, `ConsumedAt?`, `StateVersion` CAS; unique `(requester scope, idempotency digest)`), `StepUpWebhookDelivery` (`step_up_webhook_delivery`: id, `ApprovalId`, `ClientId`, `Url`, `PayloadJson`, `State`, `Attempts`, `NextAttemptAt`, `LeaseToken?`, `LeaseExpiresAt?`, `StateVersion`). Amounts are decimal strings of minor units (`Persistence/SurrealDb/Models/AGENTS.md` §amount-columns).

### 3.4 Routes (`Controllers/StepUp/`, base `api/stepup`)

| Route | Caller / auth | Behaviour |
|---|---|---|
| `POST approvals` | Relying-party backend, tenant **API key** with scope `stepup:request`; `Idempotency-Key` required | Body `{ clientId, sub, actionKind, summary, amount?{minorUnits,currency}, resourceType, resourceId, detail }`. `clientId` must belong to the key's tenant (`oidc_client.TenantId`); `sub` resolved via `oidc_pairwise_subject`; unknown pair and foreign tenant are both `404`. Picks the user's newest active device (`404 NO_ENROLLED_DEVICE` if none). Builds the `ApprovalRequest`, `subject` = AZOA user id (device-facing only; **never returned to the RP**), `issuer` = `Oidc:Issuer`, TTL `StepUp:ApprovalTtl` (clamp 60-600 s). `detail` = RP detail merged with `{amountMinor, currency, resourceType, resourceId}`. `201 { requestId, expiresAt, status }`. |
| `GET approvals/{id}` | same API key (tenant must own) | `{ requestId, status, decidedAt?, digest }`. Lazily flips `pending`→`expired`. |
| `GET devices/{deviceId}/approvals` | Device; header `X-Azoa-Device-Token` (`[AllowAnonymous]` + `[CredentialFreePublicEndpoint]`, constant-time digest match) | Pending, unexpired `ApprovalRequest` objects parsed from `request_canonical`. |
| `POST approvals/{id}/decision` | Device token | Body `{ signatures:[{alg,keyId,sig}] }`. Verify (3.1), CAS `pending→approved` on `StateVersion`, enqueue webhook. |
| `POST approvals/{id}/reject` | Device token | CAS `pending→rejected`, enqueue webhook. No signature needed (refusal is the safe direction). |
| `POST enrolment-tokens` | `FirstPartyLogin` **and** `auth_time` within 5 min **and** the token's `auth_cut` equals the user's current cut (`MemberHandoffService.cs:125` pattern) | Subject from claims only; body ignored. First device: returns a one-time token (digest stored, TTL 10 min). Subject that already has an active device: creates a pending `device.enrol` approval whose `detail.tokenFingerprint` is the new token's SHA-256 prefix, and returns the token only to be redeemable after that approval is `approved` (§6.3 "approval from an already-enrolled device, shown with the fingerprint"). |
| `POST devices` | Anonymous + enrolment token in body | Single-use CAS on the token. Validates keys: exactly one per required alg, sizes ES256 33/65, ML-DSA-65 1952, `DUPLICATE_ALGORITHM`, `POLICY_UNMET`, `UNSUPPORTED_ALGORITHM`. Returns `{deviceId, deviceToken}` once (digest stored). |
| `GET devices`, `POST devices/{id}/removal` | `FirstPartyLogin` | List own devices; removal sets `removal_pending`, effective after `StepUp:RemovalDelay` (72 h), sends a notice, cancellable by `DELETE devices/{id}/removal`. Only a first-party session may do this; tenant API keys, hosted sessions and operators have no route (§6.3). |

First key only from an AZOA first-party session is therefore structural: the only route that mints an enrolment token is `FirstPartyLogin` (which excludes API keys, child tokens and node admins).

### 3.5 Webhook

On any terminal transition, insert `StepUpWebhookDelivery` when the client has `StepUpWebhookUrl`. `StepUpWebhookWorker` (`IHostedService`, lease + `StateVersion` CAS like other outbox workers; read `Services/Webhooks/ConsentWebhookDeliveryWorker` and reuse its HTTP client and SSRF/URL validation rather than writing new) POSTs `Content-Type: application/jwt` with a compact **ES256 JWS** signed by the `webhook` key (`typ:"azoa-webhook+jwt"`, `kid`). Payload: `iss`, `aud=client_id`, `iat`, `jti`, `type:"stepup.approval.decided"`, `request_id`, `status`, `action_kind`, `resource_type`, `resource_id`, `sub` (pairwise), `digest`. RP verifies with the public JWKS, no shared secret. Retry 2xx = delivered; otherwise exponential backoff, 6 attempts, then `failed` (pollable status remains truth).

### 3.6 Server-side guard for AZOA's own money operations

`IStepUpGuard` (`Services/StepUp/IStepUpGuard.cs`):

```csharp
Task<StepUpGuardResult> RequireAsync(StepUpRequirement requirement, string? approvalId, CancellationToken ct);
```

`StepUpRequirement{ UserId, ActionKind, ResourceType, ResourceId, AmountMinor?, Currency?, Summary, Detail, IdempotencyKey }`. Behaviour:
1. `StepUp:Mode=Off` or `ActionKind` not in `StepUp:RequiredActions` → `Allowed`.
2. No active device → `DeviceRequired` (fail closed in `Enforce`).
3. `approvalId` absent → create (idempotent on user+action+resource+amount+key, so retries reuse the row) a `requesterKind=azoa` approval and return `ApprovalRequired{approvalId, expiresAt}`.
4. `approvalId` present → load; require `approved`, unexpired, and **every** requirement field (`UserId, ActionKind, ResourceType, ResourceId, AmountMinor, Currency`) equal to the stored row (an approval for another amount or resource never satisfies it); then CAS `approved→consumed` (single use). Any mismatch → `Refused` with one generic code.
Callers map `ApprovalRequired`/`DeviceRequired` to HTTP 403 `{code:"STEP_UP_REQUIRED", approvalId}` (`StepUpErrorCodes` const, because `Core/AzoaErrorCodes` is out of lane) and accept the approval id in header `X-Azoa-StepUp-Approval`. The guard composes with, and runs after, `IRealValueKycGate`/`KycAmlStreams` (§1); it never substitutes for them. Required-action names (config): `lot.close`, `handover.confirm`, `payout.release`, `hold.start`, `hold.accept`, `hold.cancel`. Wiring controllers is out of lane (§9).

## 4. Lane frontend

Writes `frontend/src/app/oidc/`, `frontend/src/app/account/`, `frontend/src/components/oidc/`, `frontend/src/content/public-documents.ts`. Follow `frontend/src/app/consent/page.tsx` for look, API-base helper and auth handling (read it first); apply `~/.gemini/UI-UX-guidance.md`: one purpose and one primary action per screen, no taglines, AZOA's existing look.

Routes and the one action each carries:
- `/oidc/login?request=` : sign in (existing login API; reuse, do not duplicate credential logic). Header names the site: verified name + domain from `GET connect/authorize/{id}`; "first time with this site" notice from `/context`. Link to create. Shows the §6 sentence: "This is your AZOA account. AZOA runs it and can freeze it for legal reasons; you will be told when that happens. Sites can only end their own membership."
- `/oidc/create?request=` : create account via the existing registration API (honour `SELF_REGISTRATION_DISABLED`), then email proof (`connect/account/email-proof`). Then continue. Used directly when `prompt=create`.
- `/oidc/consent?request=` : what the site receives (pairwise id always; email only if proven and asked; a checkbox "Let this site recognise me across AZOA sites" only for non-first-party clients requesting `azoa`; first-party shows plain text). Primary: Continue (`POST complete`, then `window.location.assign(redirectUri)`); secondary: Cancel (returns `access_denied` redirect).
- `/oidc/logout?request=` : clears the local session, calls `endsession/{id}/complete`, redirects.
- `/oidc/error?code=` : fixed-copy errors, no redirect link.
- `/account` : memberships list (site, status, what it can see, sharing toggle, "Manage in AZOA" is this page) and **Leave site** dialog showing what the site keeps and that data deletion is a separate request. `/account/devices`: list, "Add device" (shows one-time enrolment token as QR/text after a fresh-login check; for the second device shows the fingerprint and waits for approval from the first), "Remove" with the 72 h notice.
- Components: `AuthShell`, `ClientHeader`, `ConsentChoices`, `MembershipRow`, `LeaveSiteDialog`, `DeviceList`, `EnrolDevicePanel`, `oidcApi.ts` (typed calls to §2.1/§3.4). States: loading, empty, error, expired request, disabled during submit; keyboard and accessible names on every control.
- `PRIVATE_PREFIXES` (`frontend/src/content/public-documents.ts:25`): append `'/oidc'` and `'/account'` (check `/account` is absent first). Without it non-production hosts silently call the production API (§11).

## 5. Lane sdk-auth

Writes `sdk/azoa-wallet/src/auth/`, `src/index.ts`, `package.json`, `README.md`. TypeScript, ESM, no new runtime dependency (WebCrypto only; `@msgpack/msgpack` stays the only dependency, `package.json:70-72`). Components never collect credentials: no `<input>`, no password field, no token entry; they only render a button/status and hand a URL to the host.

- `auth/oidc-client.ts`: `createAzoaOidcClient({ issuer, clientId, redirectUri, postLogoutRedirectUri?, scope?, storage?, fetch? })` → `discover()`, `startSignIn({ prompt? })` (generates `state`, `nonce`, S256 verifier/challenge, stores in a transient store keyed by `state`, returns the authorize URL), `handleCallback(url)` (state match, one-shot, code exchange, ID-token verification, returns `{ claims, accessToken, expiresAt }`), `getUserInfo()`, `startSignOut()`. `auth/pkce.ts`, `auth/storage.ts`, `auth/errors.ts`.
- `auth/jwks.ts` + `auth/verify-id-token.ts`: WebCrypto `ECDSA P-256 SHA-256` over raw `r||s`; allow `ES256` only (reject `none`, HS*, RS*); check `iss`, `aud`, `azp`, `exp`/`iat` with skew, `nonce`, `at_hash` when an access token is present; refetch JWKS once on unknown `kid`. Never link accounts by email (document it; expose `claims.sub` + `claims.iss` as the identity key).
- `auth/node.ts`: `verifyAzoaToken(token, { issuer, audience, jwksUri? })`, `azoaAuthMiddleware(options)` (Express/Connect-shaped `(req,res,next)`, typed structurally so no framework import), `verifyAzoaWebhook(jwt, options)` (the §3.5 JWS). Pure WebCrypto, so it runs on Node ≥ 18 (`package.json:116`).
- `auth/elements/azoa-sign-in.ts`: custom element `<azoa-sign-in issuer client-id redirect-uri prompt label>` renders one `<button>` in shadow DOM. Click dispatches cancelable `azoa-redirect {url}`; if not `defaultPrevented` and attribute `auto-redirect` is set it assigns `location` (the existing SDK rule is "the host navigates", `src/react/AGENTS.md` §hooks). `auth/elements/azoa-approve.ts`: `<azoa-approve request-id status-url poll-interval>` shows "Approve on your AZOA device" and live status; it polls the **host's** `status-url` (the RP backend proxying `GET api/stepup/approvals/{id}`), stops at a terminal status, fires `azoa-approval-decided`. `defineAzoaElements()` registers both idempotently.
- `auth/react/`: `AzoaAuthProvider` (client + `identity` token via `useMemo`, per `src/react/context.tsx:54-70`), `useAzoaAuth()`, `<SignInButton>`, `<ApproveRequest>` with `slots` (Button/Alert) and `messages` override like the money components; React 18.3-compatible API only, optional peer; host callbacks wrapped like `callHost`.
- Package: `exports` `./auth`, `./auth/react`, `./auth/node` (shape of `package.json:15-54`); `src/index.ts` re-exports only the framework-free client and types (not React, not elements). `README.md`: usage, the no-email-linking rule, `azoa_id` gating. Bump nothing else.

## 6. Lane tests (names are the contract)

C# (`tests/AZOA.WebAPI.IntegrationTests/Oidc/`, real HTTP via `AZOATestWebApplicationFactory`; seed clients through the store; override `Oidc:*` with `WithWebHostBuilder`; drive the "frontend" step by calling `complete` with a login JWT):
1. `AuthorizeCodePkce_ToTokenToUserInfo_ReturnsPairwiseSubject`: full flow; ID token verifies against the served JWKS; `userinfo.sub == id_token.sub`; no `email` when unproven.
2. `Authorize_RefusesNonConformingRequests` (table): `plain`, missing challenge, `response_type=token`, prefix-matched redirect, retired client, `prompt=none`. Bad redirect/client assert **no** redirect.
3. `Token_WrongVerifier_IsInvalidGrant_AndSpendsCode`.
4. `Token_ReplayedCode_RevokesIssuedAccessToken`.
5. `PairwiseSub_DiffersPerClient_StableAcrossLogins`.
6. `AzoaId_FirstPartyClient_Receives` / `AzoaId_ThirdParty_OnlyWithPerSiteConsent` / `AzoaId_ConsentRevoked_Disappears`.
7. `Email_EmittedOnlyAfterMailboxProof_NeverForShell`.
8. `TokenSeparation_LoginJwtRejectedByUserInfo` and `TokenSeparation_OidcAccessTokenRejectedByFirstPartyRoutes` (also by a `[Authorize]` route through `OnTokenValidated`).
9. `PromptLogin_RequiresFreshAuthTime`; `Complete_RefusedForChildToken`.
10. `KeyRotation_NewTokensUseNewKid_OldTokensStillVerifyUntilRetire` and `Jwks_ContainsNoPrivateMaterial`.
11. `LeaveSite_RevokesGrantsAndAccessToken`; `EndSession_RedirectsOnlyToRegisteredUri`.

C# (`.../StepUp/`):
12. `StepUpFlow_Create_SignHybrid_Verify_Webhook`: enrol via first-party session, create through API key, list as device, sign with the C# `SimulatedDevice` (ES256 + ML-DSA-65 via BC), decide, assert `approved`, assert webhook JWS verifies via JWKS.
13. `Decision_RefusalMatrix` (table, only reachable distinct outcomes): ES256 only → 422 `MISSING_SIGNATURE`; signature over another request → 422 `BAD_SIGNATURE`; after expiry → 410; second decision → 409.
14. `Enrolment_FirstKeyOnlyFromFirstPartySession` (API key, child token → 403) and `Enrolment_SecondDeviceNeedsApprovalFromFirst`.
15. `Guard_BlocksUntilApproved_ThenConsumesOnce`; `Guard_ApprovalForDifferentAmount_DoesNotSatisfy`.
16. `CreateApproval_ForOtherTenantsClient_IsNotFound` and `CreateApproval_WithoutStepUpScope_IsRefused`.
17. `Webhook_RetriesThenDelivers`.
18. `CanonicalJson_AndDigest_MatchNobleVectors`, `Verifier_AcceptsNobleSignedEnvelope`: fixture `StepUp/Vectors/approval-vectors.json` produced by noble (the real suites). Absent fixture = failing test, not a skip.

SDK (vitest, `sdk/azoa-wallet/tests/auth/`): `pkce.test.ts` (RFC 7636 S256 vector), `client-flow.test.ts` (authorize URL params; state mismatch and replayed callback rejected; nonce mismatch rejected), `verify-id-token.test.ts` (table: `alg:none`, HS256, wrong `aud`, expired, bad signature, unknown `kid` refetches once), `node-middleware.test.ts` (accepts valid, 401 otherwise), `verify-webhook.test.ts`, `elements.test.ts` (shadow DOM has no `input`; redirect event cancelable; approve element stops polling at terminal status), `react-auth.test.tsx` (new `subject`/identity resets state).
Cut on purpose: getter/setter, discovery-JSON snapshot, per-claim unit tests (covered by 1).

## 7. Cross-lane contracts (change these only here)

- Claim/const names: `OidcClaims.TokenUseAccess="oidc_access"`, `TokenUseId="oidc_id"`, `AzoaId="azoa_id"`.
- oidc-core owns `IOidcSigningKeyService` (`GetActiveSigningCredentialsAsync(purpose)`); step-up consumes it for purpose `webhook`. `OidcPairwiseSubject` reverse lookup is exposed as `IPairwiseSubjectService.ResolveAsync(clientId, sub)`, consumed by step-up.
- Frontend ↔ backend request-id contract: `?request=<opaque id>` only.

## 8. Lane write scopes (given; unchanged)

oidc-core `Services/Oidc/ Controllers/Oidc/ Models/Oidc/ Program.cs appsettings.json appsettings.Development.json`; step-up `Services/StepUp/ Controllers/StepUp/ Models/StepUp/`; frontend `frontend/src/app/oidc/ frontend/src/app/account/ frontend/src/components/oidc/ frontend/src/content/public-documents.ts`; sdk-auth `sdk/azoa-wallet/src/auth/ src/index.ts package.json README.md`; tests `tests/AZOA.WebAPI.IntegrationTests/Oidc/ …/StepUp/ sdk/azoa-wallet/tests/auth/`.

## 9. Out of lane (needed, not assigned)

1. **POCO location.** New tables conventionally live in `Persistence/SurrealDb/Models/` (`HostedSession.cs:9`). The lanes put them in `Models/Oidc/`, `Models/StepUp/`; the generator and `SchemaGoldenOrphanTests` must discover them. Regenerate goldens (`Persistence/SurrealDb/AGENTS.md` §generation) and move files if discovery is by namespace.
2. **Store location.** Typed stores sit in `Services/Oidc/Stores/` instead of `Providers/Stores/Surreal/` + `Interfaces/Stores/`.
3. `Services/NodeAdmin/NodeAdminRoutePermissions.cs`: a row per new operator route (`api/admin/oidc/*`); otherwise `NodeAdminRoutePermissionGateTests` fails and node admins are denied (`Controllers/AGENTS.md` §node-admin). Plus `tests/AZOA.WebAPI.Tests/Architecture/Inventories/RouteAuthorization/*.json`.
4. `Core/AzoaScopes.cs`: add `stepup:request`, or issuance drops it (`ScopesRestricted` path) and the API-key route is unusable.
5. Guard call sites (`IStepUpGuard.RequireAsync`): `Controllers/HoldCommandsController.cs:47,88,145`, the fiat payout controller, and wherever lot close / handover confirm / payout release live. A grep for those names in `Controllers/Services/Managers` found none, so their location is unconfirmed.
6. `sdk/azoa-wallet/tsup.config.ts`: entries `src/auth/index.ts`, `src/auth/react/index.ts`, `src/auth/node.ts`; extend the `use-client-directive` plugin to `dist/auth/react/index.{js,cjs}` (`src/react/AGENTS.md` §build).
7. `frontend/next.config.*`: proxy or rewrite `/.well-known/*` and `/connect/*` to the API if the issuer is the frontend origin.
8. `tests/AZOA.WebAPI.IntegrationTests/appsettings.IntegrationTest.json` if the `WithWebHostBuilder` override is insufficient.
9. Vector generator in the authenticator repo (e.g. `tools/emit-vectors.ts`) emitting `approval-vectors.json`; the repo has no vectors today.
10. `Controllers/AGENTS.md` / `Services/AGENTS.md` pointers to the new lane notes.

## 10. Deferred (with trigger)

Refresh tokens (when a first-party SPA needs sessions > 10 min); `prompt=none`/SSO cookie (when silent re-auth is requested); per-site KYC-level claim (§6.2, after identity reuse rule ships); automated DNS verification of redirect hosts (before self-service client registration); delayed key removal notices by real email (once `IOutboundEmailSender` has a live provider); CURZI third key.

## 11. Unconfirmed (verify in the integration pass)

- BouncyCastle 2.6.2 exposes ML-DSA-65 verify with an empty context compatible with noble.
- noble `p256` public-key encoding (33-byte compressed assumed) and low-S behaviour; resolved by test 18.
- `IOutboundEmailSender` method shape and whether `User.IsVerified` (`Models/User.cs:19`) has any provenance worth using.
- Whether `Controllers/*` authorization inventories include `[CredentialFreePublicEndpoint]` routes with a custom header token.
- Existing frontend login and registration API helpers and whether `/account` is already a private prefix.
