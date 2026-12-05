---
type: doc
scope: docs/node-operations
---

# OIDC and app links

AZOA is an OpenID Provider (authorization code + PKCE S256, ES256, pairwise `sub`). OIDC tokens never replace the HS256 login JWT, and OIDC
access tokens are refused on AZOA API routes (`Services/Oidc/AGENTS.md` §token-separation). Enrolment and KYC calls from a client use the password
session token (`docs/NODE-HOST.md:942-943`).

## Endpoints (API origin)

`/.well-known/openid-configuration`, `/.well-known/jwks.json`, `connect/authorize`, `connect/token`, `connect/userinfo`, `connect/endsession`
(`Controllers/Oidc/OidcProtocolControllers.cs:39-205`). The issuer is `Oidc__Issuer`, which equals the API custom domain, as observed
`https://api.azoa.ardanova.com`. Login and consent pages live on the site (`Oidc__FrontendBaseUrl`; `frontend/src/app/oidc/*`).

## Clients

Registered by `POST /api/admin/oidc/clients` (route map: `catalog.manage` plus a recent login; the legacy operator qualifies;
`NodeAdminRoutePermissions.cs:84`). So **`ai-operator` cannot register clients**; the owner or the legacy operator does. Retire:
`POST /api/admin/oidc/clients/{clientId}/retire`; list: `GET /api/admin/oidc/clients`.

Request fields (`Models/Oidc/OidcDtos.cs:34-46`): `displayName`, `verifiedDomain` (both required), `tenantId?`, `firstParty`, `allowSignup`,
`confidential`, `redirectUris[]`, `postLogoutRedirectUris[]`, `stepUpWebhookUrl?`, `dnsVerifiedAt?`. The node generates `clientId`; a confidential
client's secret is returned once (`RegisterClientResponse`). Redirect URIs must be absolute `https`, no fragment, no wildcard
(`Services/Oidc/OidcMembership.cs:138-139`). A host belonging to a retired client cannot be reused (`:154-156`).

As observed on 2026-12-05: the mobile app's public client id is `azoa_yR0T2xsDJ7mdq_kugzJP0g` with redirect
`https://azoa.ardanova.com/app/oidc`.

**Doc drift:** `docs/NODE-HOST.md:932-941` says not to register the mobile client in production yet and that the custom scheme
`azoa-auth://oidc` is refused. The refusal is correct (`OidcMembership.cs:138`), but the live setup solved it with an https App Link, so the
"do not do this yet" caution is out of date. Procedure: [runbooks/register-oidc-client.md](runbooks/register-oidc-client.md).

## App Links file

`frontend/public/.well-known/assetlinks.json` names package `app.azoa.authenticator` and its signing-certificate fingerprints; Next serves it as
`application/json` (`frontend/next.config.js:44-47`). It must be served unredirected from the canonical host,
`https://azoa.ardanova.com/.well-known/assetlinks.json`. The browser fallback route for the redirect is `frontend/src/app/(auth)/app/oidc/page.tsx`
(it removes the authorization code from the address bar before anything else reads it).

## Signing keys

P-256 keys sealed with Data Protection; rotation is `POST /api/admin/oidc/keys/rotate` (`keys.rotate`) or automatic every
`Oidc__KeyRotationInterval` (default 30 days), with the old key `retiring` for access lifetime + overlap. The key ring lives on the `/app/data`
volume; if it is lost, the node rotates instead of failing, and the orphaned key stays in JWKS as `retiring` (`Services/Oidc/AGENTS.md`
§signing-keys, §data-protection). Whether the live API has that volume mounted is unverified.

**Verify:** `curl -s https://api.azoa.ardanova.com/.well-known/openid-configuration` returns JSON whose `issuer` equals `Oidc__Issuer`;
`curl -sI https://azoa.ardanova.com/.well-known/assetlinks.json` returns `200` with `content-type: application/json` and no redirect;
`GET /api/admin/oidc/clients` lists the client as `active`.
