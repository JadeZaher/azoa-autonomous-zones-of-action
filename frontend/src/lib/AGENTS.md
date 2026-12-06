# Frontend shared library

## Runtime API origins

`API_URL` is the public API origin used by browsers. The dynamic root layout reads it at request time through `resolveServerApiUrl()` and injects only that origin into `window.__RUNTIME_CONFIG__`. `readInitialApiUrl()` keeps the same public origin during SSR and in the browser; an internal container hostname must never enter that injected configuration.

`INTERNAL_API_URL` is an optional server-to-server origin for frontend health probes and the operator BFF. `resolveInternalApiUrl()` falls back to the public origin when absent. In separate compose containers, `API_URL=http://localhost:5200` reaches the host-published API from the user's browser while `INTERNAL_API_URL=http://azoa-api:5000` reaches the API service from the frontend container. Container loopback points to the frontend itself, so a single localhost origin cannot serve both callers. Railway may continue using the public HTTPS origin when no internal origin is configured.

Both origins reject credentials, non-HTTP(S) schemes, paths, query strings and fragments. Production requires public HTTPS. The existing `AZOA_ALLOW_INSECURE_LOCAL_API=true` opt-in permits only private/local HTTP for local container stacks; adding an internal origin does not bypass this requirement. Internal-origin values are never included in browser configuration.

The module stays free of React/SDK imports to avoid a cycle when both the root layout and browser SDK singleton use it. Plain server environment values are read per request; public `NEXT_PUBLIC_*` values remain build-time constants. The installed Next.js environment-variable guide documents this distinction in `node_modules/next/dist/docs/01-app/02-guides/environment-variables.md`.

## Node posture

`node-posture.ts` classifies `GET /api/network` as `test`, `real` or `unknown`; the root layout reads it on the server (`resolveInternalApiUrl()`, 2.5 s timeout, 15 s revalidate) so public pages, which carry no browser API origin, can show it too. `real` requires `blockchainMode: "live"` AND `defaultNetwork: "mainnet"`. `test` is `simulated` OR a devnet/testnet default. A failed read, a node that omits its mode, or any unrecognised value is `unknown`, never `real`: the banner then says the status is unavailable. `components/shared/node-posture.tsx` renders the fixed bottom strip (absent only on `real`, never dismissible), publishes its height as `--node-banner-height` (body padding and the dashboard's full-height shell subtract it), and exports `TestTag` for amounts. The marker sits at the bottom so it never collides with the landing's fixed header or the operator console's sticky one.

`noindex` is deliberately not applied: the canonical public domain may itself run simulated payloads, and a posture-driven `robots` rule would de-list the marketing site. Private routes are already `noindex` in `app/layout.tsx`.

## Sign-up messages

`account-messages.ts` holds the password and username rules shown up front, the pre-submit check (`validateRegistration`) and the ordered rule table that turns an `SdkError` into one sentence (`registrationErrorMessage`, `signInErrorMessage`). `azoa-context.tsx` applies them so forms never see a status line, field name or JSON. Add a new refusal as a row in the table, with a row in `walk-on.slice.test.tsx`.

## Public pages and the API origin

Public HTML omits the API origin (`injectsRuntimeApi`), and the SDK singleton reads its origin once at import. A client-side `Link` from a public page into `/login` or `/register` would therefore keep the production fallback origin for the whole session. Public entry points into the app (`LandingNav`, the landing CTAs, `WorkflowFunnelGate`) use plain `<a>` so the app route loads fresh with the injected origin.

Runtime config is injected by default: `injectsRuntimeApi` (`content/public-documents.ts`) is false only for a public document (the explicit deny list; `isPublicDocument`), never for a route someone forgot to list (live defects: `/invite`, then `/confirm-email` and `/app/*`, then `/runs/*`, each served with no API origin). `src/app/runtime-config-on-every-route.test.tsx` walks every `page.tsx`, renders the root layout for each and fails for any non-public route whose HTML lacks the config. `PRIVATE_PREFIXES` now only feeds robots.txt. If a document still lacks the origin, the SDK client refuses to call it (`refuseOrigin`, `CONFIGURATION_MISSING`, "Can't reach AZOA right now" - never read as signed out or a wrong password) and `reloadForRuntimeConfig` reloads the same URL once (30 s guard); the dashboard layout leaves a signed-out member to `/login?returnTo=` by a full navigation (`pageNavigation`), so the sign-in page is served with its own config. Pages that call the API also guard with `hasBrowserApiOrigin()`.

## Canonical origin

The API allows CORS only from `PUBLIC_ORIGIN`, so the app answers nowhere else: `proxy.ts` 308-redirects any request whose host (`x-forwarded-host`, else `host`) differs from `PUBLIC_ORIGIN`'s host to the same path and query there. Unset `PUBLIC_ORIGIN` disables it (local, compose). `/api/health` and `/health` (Railway's probes, `deploy/railway/template.json`) are exempt, and `_next` assets are outside the proxy matcher. Pure decision in `canonical-origin.ts`.
