# Services/Oidc — OIDC provider notes

Plan: `docs/design/oidc-provider.md` §2. AZOA is an OpenID Provider (code + PKCE S256, ES256, pairwise `sub`) for relying parties; it never replaces the HS256 login JWT.

## §token-separation
OIDC tokens are ES256 with `kid`; `OidcTokenValidator` pins `ValidAlgorithms=[ES256]`, `ValidTypes`, keys from `IOidcSigningKeyService` only, so a login JWT can never pass it. Reverse direction: the first statement of `OnTokenValidated` in `Program.cs` fails any principal with `token_use ∈ {oidc_access, oidc_id}` (`OidcClaims.IsOidcToken`). `Jwt:Key` is read by no class here.

## §mcp-connector
A third token kind, `mcp_access`, is issued from these endpoints for the public MCP connector when an authorize request carries the RFC 8707 `resource`; refresh tokens exist only for it. Rules and stores: `Services/McpConnector/AGENTS.md`. `OnTokenValidated` refuses `mcp_access` on API routes exactly as it refuses `oidc_*`.

## §single-use-and-replay
`oidc_authorization_code` id is the hex SHA-256 of the code. `TryConsumeCodeAsync` is one conditional UPDATE (`consumed_at = NONE AND expires_at > now`); `ExchangeAsync` spends the code BEFORE checking verifier/redirect/client, so a wrong verifier burns it. A code seen already consumed (or a lost CAS race) marks that code's `revoked_at`; userinfo refuses any jti whose code is revoked or unknown.

## §email-and-azoa-id
`email`+`email_verified` only together, only with an `oidc_email_proof` row whose digest matches the user's CURRENT address (`OidcClaimsBuilder`). `User.IsVerified` is not trusted. `azoa_id` is emitted only with scope `azoa` and (first-party client or per-site consent), silently absent otherwise; userinfo re-reads consent so revocation takes effect immediately.

## §signing-keys
P-256 keys, PKCS#8 stored as DataProtection ciphertext (`azoa.oidc.signing-key.v1`), `kid` = RFC 7638 thumbprint. Rotate: new key active, old key `retiring` until `access lifetime + KeyOverlap`, then `retired` (`OidcKeyRotationWorker`, every 5 min tick, rotates after `KeyRotationInterval`, and purges expired `oidc_pending_request` rows via `SweepExpiredPendingAsync`). Purposes `oidc` and `webhook` (consumed by the step-up lane).

## §jwks-never-empty
`GetJwksAsync` calls `EnsureKeysAsync` first (the boot `OidcKeyRotationWorker` runs concurrently with the first request, and a failed first tick waits 5 min), and the JWKS endpoint answers 503 + `Retry-After` rather than a cacheable empty 200. A key-store read failure throws (500), never an empty set. Concurrent first-use seeding can mint two active keys; both are published, so verification still works.

## §cors
Active-client origins are cached 60 s in `IMemoryCache` (`OidcCorsPolicyProvider.OriginsCacheKey`), evicted by `SurrealOidcStore` on client create/retire. `OidcCorsPolicyProvider` wraps `DynamicCorsPolicyProvider` (registered in place in `Program.cs`): `OidcClients` admits only origins of active clients' redirect URIs; `OidcPublic` is open GET for discovery/JWKS.

## Store
`IOidcStore`/`SurrealOidcStore` (one typed store for all ten tables; the plan's per-table `Stores/` split was collapsed). Only typed `SurrealQuery<T>`, `SurrealWriter.Create/Upsert/UpdateOnly/DeleteOnly`; no raw SurrealQL.

## §client-scoped-signup
`POST connect/authorize/{requestId}/signup` and `POST connect/authorize/{requestId}/wallet-signup` (anonymous, `financial` limiter) are the only account-creation paths OIDC adds, and `/api/auth/register` stays exactly as `SelfRegistrationPolicy` leaves it. Both succeed only for a live parked authorize request with `prompt=create` whose client has `allow_signup` (operator opt-in at registration), once per request (`signup_claimed` CAS, never released); every ineligible request answers 404. `RegisterForClientAsync` re-verifies and claims the pending row for password signup (`Registration:Enabled=false` blocks password signup). `WalletAuthManager.AuthenticateForOidcClientAsync` re-verifies the pending row, verifies a request-bound signature over `AZOA-OIDC-WALLET-v1|{requestId}|{clientId}` (Ed25519 `did:key`/Solana/Algorand, ECDSA P-256 low-S `p256`/`es256`, or Ethereum secp256k1), claims `signup_claimed`, creates or locates the pseudonymous `Tier 1` wallet account with zero email/password even when `Registration:Enabled=false`, and returns a `FirstPartyLogin` JWT via `UserLoginTokenIssuer` (`Jwt:Key` stays outside `Services/Oidc`). Per-address and per-client hourly budgets (`Oidc:SignupPerAddressPerHour`, `SignupPerClientPerHour`, `OidcSignupThrottle`) answer 429.

## §tenant-roles
`tenant_membership.roles` holds explicit `owner` / `finance_approver` (no role implies another; an active membership is always `member`). Authority is decided only by `ITenantAuthorityResolver.ResolveRoleAsync` (decision case `TenantRole`), through the policies `TenantRoleOwner`, `TenantRoleFinanceApprover`, `TenantRoleMember` which read the explicit `{tenantId}` route value. No endpoint uses them yet; assigning roles is deferred until the tenant-onboarding track defines who may grant `owner`. `OidcAuthorizeService.CompleteAsync` carries existing roles across re-completion.

## §data-protection
Signing keys are sealed with Data Protection (`azoa.oidc.signing-key.v1`, never `Jwt:Key` or `AZOA:WalletEncryptionKey`). The key ring is the existing `DataProtection:KeyRingPath` volume (deploy/railway/DEPLOY.md; `Program.cs` already refuses to boot without it outside Development/IntegrationTest) and `OidcRuntimeSafety` repeats the requirement for the OIDC keys. If the ring is ever lost, `GetActiveSigningCredentialsAsync` rotates instead of failing forever; the orphaned key stays in JWKS as `retiring` so tokens it signed still verify.
