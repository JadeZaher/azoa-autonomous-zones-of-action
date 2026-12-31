---
type: qa-summary
round: 4
environment: railway-ardanova-production
date: 2026-10-18
updated: 2026-10-26
---

# Round 4 QA Summary (Consolidated)

Consolidated from `qa-live-2026-10-18.md`, `qa-test-accounts.md`, `round4-lane-qa-api.md`,
`round4-lane-qa-web.md`, and `round4-post-qa-deferrals.md` (all five fragmented files removed).
No credentials, tokens, API key prefixes, or secret environment-variable names are included here.

## Live QA Passes (2026-10-18, Railway production)

- **Pass 1 (`d0e9eed1`, headless Playwright + API checks):** 25 passed, 9 failed, 7 blocked. No real money moved (Stripe unconfigured on `azoa-api`). Cross-user isolation held across wallet, API key, action, KYC, and profile probes.
- **Re-run (`0de1b99d`, after `r4/qa-api` + `r4/qa-web` fixes):** All **9 previously failing flows passed**. Of the 7 previously blocked flows, **2 unblocked** (email registration/login end to end under D-12; operator UI writes, step-up, and sign-out), and **5 remained blocked** on owner/vendor configuration (KYC, KYB/child provisioning, Stripe test checkout, cash-out payout account, real-money out of scope).
- **Search opt-in live verification (`9c2f4580`):** Discoverability opt-in (`Discoverable`, default `false`) verified live; operator search route (`POST /api/search/operator`) enforces `Operator` policy and refuses API keys and ordinary users.

## QA Test Accounts Overview

- Five Solana wallet-identity QA accounts (`USER1`, `USER2`, `TENANT`, `DAPPDEV`, `MANAGER`) plus two email/password accounts (`EMAIL1`, `SMOKE`) created under D-12, and the seeded `node-operator` principal.
- Secret material (ed25519 keys, passwords, tenant API key, operator credentials) was never committed; test-account handles live only in gitignored local `.env` or Railway service configuration.
- Note: a database reset removes QA accounts; deterministic wallet-identity IDs regenerate on sign-in, while roles and keys must be re-granted.

## Findings & Fixes (`r4/qa-api` and `r4/qa-web`)

| ID | Severity | Area | Summary & Status |
| --- | --- | --- | --- |
| **C1** | CRITICAL | Operator BFF | Same-origin check compared public `Origin` against container URL behind Railway proxy, blocking all BFF mutations. Fixed via `expectedPublicOrigin` (`PUBLIC_ORIGIN` or single-valued forwarded headers). **Fixed-verified.** |
| **H-A** | HIGH | Account policy | Wallet/OAuth first sign-in bypassed `SelfRegistrationPolicy`. Fixed (D-11) to honor registration policy post-proof (`403 SELF_REGISTRATION_DISABLED`, OAuth `registration_closed`). **Fixed in code** (closed-node refusal not live-verifiable while D-12 is open). |
| **H-B** | HIGH | Onboarding | No closed-node first-tenant bootstrap path. **Resolved by owner decision D-12** on QA node. |
| **H1** | HIGH | Login | Wrong password triggered token refresh and showed "network request failed". Fixed in SDK credential-exchange paths. **Fixed-verified.** |
| **H2** | HIGH | API keys UI | Page crashed on CSV `scopes` and mismatched field names. Fixed with `normalizeApiKeyScopes` and typed DTO fields. **Fixed-verified.** |
| **H3** | HIGH | `/fungible-mint` | SDK expected envelope on bare-array endpoint. Fixed via `requestBare`. **Fixed-verified.** |
| **H4** | HIGH | Profile save | Wallet handles with hyphens failed validator regex and dropped ProblemDetails errors. Fixed via unified `Helpers/UsernameRules.cs` (reserving generated prefixes for new names) and frontend field errors. **Fixed-verified.** |
| **H5** | HIGH | User API | `GET /api/user/{self}` leaked `passwordHash` via `AZOAResult<object>`. Fixed with `UserProfileResponse` allowlist, `[JsonIgnore]`, and `ResponseCredentialGateTests` (which also caught/fixed `IActionGraphBundle.PrivateKeyHash`). **Fixed-verified.** |
| **M1** | MEDIUM | `/admin/*` | Unreachable by any principal and showed fake `0.00 USD` next to 403. Moved under `/operator/{payouts,reversals,parked-runs}`, removed duplicate `/admin/sagas`, guarded empty states. **Fixed-verified.** |
| **M2** | MEDIUM | `/operator/chains` | Ethereum recovery threw 500 when disabled. Fixed via non-throwing probe returning `409 ETHEREUM_RECOVERY_UNAVAILABLE` with neutral UI copy. **Fixed-verified.** |
| **M3** | MEDIUM | Top-up | Unconfigured Stripe returned generic retryable copy and saved pending record. Fixed via `503 PAYMENTS_NOT_CONFIGURED` and disabled UI. **Fixed-verified.** |
| **M4** | MEDIUM | Action builder | `dapp:user` saw bare 403. Fixed with role-required explanation copy. **Fixed-verified.** |
| **M5** | MEDIUM | User directory | `GET /api/user` enumerated all users. Locked to `[Authorize(Policy = "Operator")]`. **Fixed-verified.** |
| **L1–L10, NEW-1..3** | LOW/INFO | UX/API hygiene | `L2` (removed config key names from KYC refusal copy), `L9` (legacy bootstrap vars deleted on Railway), `L10` (cash-out label), and partial `L1`/`L6` fixed. Remaining LOW/INFO items: `L3` (expected-state 403/404/503 console noise), `L4` (local-only sign-out confirmation), `L5` (`/login` while signed in), `L6` (`DELETE /api/action/{other}` 403 vs `GET` 404 from role gate), `L7` (network label mismatch), `L8` (action builder list refresh/validate UI), `NEW-1` (sidebar "ADMIN" group visible to non-operators), `NEW-2` (unchanged fee schedule publish no-op), `NEW-3` (WTT stage-key keyring DEGRADED info). |

## Verification & Bridge Updates (2026-10-26)

- **Lane gates at merge:** SDK 319 passed (`tsc`, `build`, `vitest`); Frontend 287 unit + 23 browser passed (`typecheck`, `lint` 0 errors, `build`); Backend 1608 targeted tests passed (`azoa.sln` build 0 errors).
- **Bridge & CI closeout (`2026-10-26`):** Shared per-process test encryption key fixed integration factory boot; onboarding/KYC/KYB in-process coverage passed 36/36; unit suite reached **5509/5509**; GitHub Actions run `40309480218` (`93e601670`) passed all 9 jobs green (unit, integration on SurrealDB container, E2E 5/5 incl. simulated Stripe settlement, gitleaks, schema, perf, SDK, frontend, Railway blueprint).

## Remaining Release Blockers & Engineering Carried Forward

- **Release blockers still open:** Enable Railway "Wait for CI" (now actionable after green CI); finalize public self-registration policy before launch (D-12 is QA-only); live **Identomat** KYC/KYB drill (blocked on vendor trial account); live **Stripe** test-mode drill; production activation pins (`D-7`, `Wtt:Enabled`, webhooks, child credentials).
- **Engineering carried forward:** D-10 transfer provenance + `on_ramp_lot.created_at` index (`RV-L3 R2-3`); owner cancel of unsigned client-signed Ethereum plan; passing caller-verified owner into `IHolonStore`/`IWalletStore.DeleteAsync`; WTT six-route protocol fixtures; real child-JWT/wallet-signature HTTP flows; wallet-ownership-proof/submit-signed browser UI; search facet/scale follow-ups; retired-vocabulary frontend ratchet; LOW sweep items above.
