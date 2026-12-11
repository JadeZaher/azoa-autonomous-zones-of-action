---
type: doc
scope: docs/node-operations
---

# Mobile authenticator

The AZOA Authenticator (repository `Escherbridge/azoa-authenticator`, Android package `app.azoa.authenticator`) handles invite onboarding,
sign-in, MFA approvals and identity verification. Its own build, release and signing documentation lives in that repository (`docs/` and release notes);
this page covers only what the node must have configured for it.

| Node-side requirement | Where |
|---|---|
| A public OIDC client with an https redirect on the site | [oidc-and-app-links.md](oidc-and-app-links.md); as observed: client `azoa_yR0T2xsDJ7mdq_kugzJP0g`, redirect `https://azoa.ardanova.com/app/oidc` |
| The Android App Links file served unredirected | `https://azoa.ardanova.com/.well-known/assetlinks.json` (`frontend/public/.well-known/assetlinks.json`, `frontend/next.config.js:44-47`); it names the package and signing-certificate fingerprints |
| The browser fallback page | `frontend/src/app/(auth)/app/oidc/page.tsx` |
| Invitation links that the app can open | `https://azoa.ardanova.com/invite#<token>` (`Registration__Invitations__BaseUrl`) |
| An API origin whose certificate is valid | [domains-and-certificates.md](domains-and-certificates.md) |

Distribution (as stated by the owner): a self-hosted F-Droid repository at `https://fdroid.azoa.ardanova.com/repo` (published on Cloudflare R2; APK `app.azoa.authenticator_1.apk`). Official F-Droid inclusion is blocked by the camera
library's proprietary scanner ([known-gaps.md](known-gaps.md)).

If the signing certificate changes, update `assetlinks.json` in the repo and deploy; App Links verification fails until it matches.

**Verify:** the three `curl` checks in [oidc-and-app-links.md](oidc-and-app-links.md); on a device, opening an invite link offers the app.
