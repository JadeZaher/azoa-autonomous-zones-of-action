# Services/Oidc — OIDC provider notes

Plan: `docs/design/oidc-provider.md` §2. AZOA is an OpenID Provider (code + PKCE S256, ES256, pairwise `sub`) for relying parties; it never replaces the HS256 login JWT.

## §token-separation
OIDC tokens are ES256 with `kid`; `OidcTokenValidator` pins `ValidAlgorithms=[ES256]`, `ValidTypes`, keys from `IOidcSigningKeyService` only, so a login JWT can never pass it. Reverse direction: the first statement of `OnTokenValidated` in `Program.cs` fails any principal with `token_use ∈ {oidc_access, oidc_id}` (`OidcClaims.IsOidcToken`). `Jwt:Key` is read by no class here.

## §single-use-and-replay
`oidc_authorization_code` id is the hex SHA-256 of the code. `TryConsumeCodeAsync` is one conditional UPDATE (`consumed_at = NONE AND expires_at > now`); `ExchangeAsync` spends the code BEFORE checking verifier/redirect/client, so a wrong verifier burns it. A code seen already consumed (or a lost CAS race) marks that code's `revoked_at`; userinfo refuses any jti whose code is revoked or unknown.

## §email-and-azoa-id
`email`+`email_verified` only together, only with an `oidc_email_proof` row whose digest matches the user's CURRENT address (`OidcClaimsBuilder`). `User.IsVerified` is not trusted. `azoa_id` is emitted only with scope `azoa` and (first-party client or per-site consent), silently absent otherwise; userinfo re-reads consent so revocation takes effect immediately.

## §signing-keys
P-256 keys, PKCS#8 stored as DataProtection ciphertext (`azoa.oidc.signing-key.v1`), `kid` = RFC 7638 thumbprint. Rotate: new key active, old key `retiring` until `access lifetime + KeyOverlap`, then `retired` (`OidcKeyRotationWorker`, every 5 min tick, rotates after `KeyRotationInterval`). Purposes `oidc` and `webhook` (consumed by the step-up lane).

## §cors
`OidcCorsPolicyProvider` wraps `DynamicCorsPolicyProvider` (registered in place in `Program.cs`): `OidcClients` admits only origins of active clients' redirect URIs; `OidcPublic` is open GET for discovery/JWKS.

## Store
`IOidcStore`/`SurrealOidcStore` (one typed store for all ten tables; the plan's per-table `Stores/` split was collapsed). Only typed `SurrealQuery<T>`, `SurrealWriter.Create/Upsert/UpdateOnly/DeleteOnly`; no raw SurrealQL.
