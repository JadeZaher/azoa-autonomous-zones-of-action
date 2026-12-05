---
type: doc
scope: docs/node-operations
---

# Configuration

.NET configuration: environment variable `A__B__C` equals key `A:B:C`. Names only; **no secret values**.
"Prod class" is how the live node sets it: `secret` (host secret store), `set` (non-secret value set on Railway),
`default` (shipped default is right), `observed` (value stated by the owner on 2026-12-05).
Defaults are from `appsettings.json` unless another source is given. Fuller descriptions: `docs/NODE-HOST.md` section 3.

## Environment: Staging vs Production

The live API runs as `ASPNETCORE_ENVIRONMENT=Staging` (observed). Consequences, each checked in code:

| What | Behaviour on Staging | Source |
|---|---|---|
| `appsettings.Production.json` | not loaded (it sets log level Critical, `DataProtection:KeyRingPath`, `Registration:Mode=InviteOnly`, JSONL exception log); everything must come from env vars | `appsettings.Production.json:1-26` |
| Surreal runtime-credential guard, Simulated-chain guard | skipped (`IsProduction()` is false) | `Program.cs:147-150` |
| Production KYC-provider-must-be-real guard | skipped; `manual`/`mock` providers are still refused outside Development/Local/Test/CI/Testnet/IntegrationTest | `Services/Kyc/KycRuntimeSafety.cs:72`, `:118` |
| Verbose debug errors | not force-disabled; off only because `AZOA:DebugErrors` is unset (defaults to Development only) | `Program.cs:2083` |
| Legacy registration switches | read as non-Production (open) unless `Registration:Mode` is set | `Managers/UserManager.cs:511-518` |
| Seeded-admin and federated-login safety | `IsProduction()` branches skipped | `Services/Admin/SeedAdminHostedService.cs:49`, `Services/Auth/ExternalAuthRuntimeSafety.cs:72` |
| Providers that deny missing custody services | still deny on Staging | `Providers/Blockchain/Algorand/AlgorandProvider.cs:2512` |
| `ReturnTokenToTenant` guard | enforced (deliberately not `IsProduction()`) | `Program.cs:2045-2051` |

Net: on Staging, safety rests on explicit settings, not on the Production name. Do not rely on a guard without checking it
against this table. Whether to rename the environment to `Production` is an owner decision (it also changes the guards
above); it is in [known-gaps.md](known-gaps.md).

## Data store and boot

| Key | Does | Default | Prod class | Source |
|---|---|---|---|---|
| `SurrealRuntime__Endpoint`, `__Namespace`, `__Database`, `__User`, `__Password`, `__AuthenticationScope=Database` | API connection as the database-scoped EDITOR user | none | set / secret (password) | `docs/NODE-HOST.md:121-127` |
| `SurrealRuntime__G1DurabilityAcknowledged` | must be `true` or the node refuses to boot | none | set | `Program.cs:2139-2148` |
| `AZOA_SKIP_MIGRATIONS` | `1` keeps schema credentials out of the API | unset | set (live value unverified) | `docker-entrypoint.sh:158-171` |
| `SURREALFORGE_URL/NS/DB/USER/PASS`, `AZOA_RUNTIME_USER`, `AZOA_RUNTIME_PASSWORD` | schema job only; owner credentials never on the API | none | secret | `docker-entrypoint.sh:35-62` |
| `DataProtection__KeyRingPath` | persistent key ring (volume `/app/data`); required outside Development/IntegrationTest | empty | set | `appsettings.json:16-19`, `Program.cs:61-71` |
| `PORT` | bind port, injected by Railway | 5000 | injected | `docker-entrypoint.sh:174` |
| `ForwardedHeaders__Enabled`, `__TrustAll`, `__EdgeOnlyDeploymentAcknowledged` | trust Railway's proxy headers | all false | set | `appsettings.json:37-44` |
| `Cors__AllowedOrigins__N` | allowed browser origins | `[]` | set | `appsettings.json:108` |

## Authentication, identities

| Key | Does | Default | Prod class | Source |
|---|---|---|---|---|
| `Jwt__Key` | HS256 login-token key; also derives the node-admin challenge key | empty | secret | `appsettings.json:61-65` |
| `NodeOperator__Username`, `__Password`, `__CredentialRevision` | legacy operator seed; revision is monotonic | empty / 0 | secret (password) | `appsettings.json:83-89` |
| `NodeOperator__SessionMinutes` | legacy operator session length, clamped 5-30 | 20 | default | `appsettings.json:83-89` |
| `NodeAdmin__RootPublicKeys`, `__RootKeyRevision` | break-glass root keys; revision monotonic | unset | set | `Services/NodeAdmin/AGENTS.md` §configuration |
| `NodeAdmin__Audience` | API's canonical origin (`https://host`, no path); missing -> admin login 503 | `PUBLIC_ORIGIN` | set | `Services/NodeAdmin/NodeAdminRuntime.cs:15` |
| `NodeAdmin__SessionMinutes` | admin session length, clamped 5-30 | 15 | default | `Services/NodeAdmin/NodeAdminOptions.cs:18` |
| `NodeAdmin__EnrollmentMinutes`, `__ChallengeKey` | enrollment window (10-240), optional MAC key | 240 / derived | default | `Services/NodeAdmin/AGENTS.md` §configuration |
| `AdminBootstrap__SeedEmail/SeedSecret` | legacy; do not use | empty | unset | `appsettings.json:90-94` |

## Registration and onboarding

| Key | Does | Default | Prod class | Source |
|---|---|---|---|---|
| `Registration__Mode` | `Open` / `InviteOnly` / `Closed`; wins over legacy switches | unset | observed `InviteOnly` | `Managers/UserManager.cs:488`, `Services/PlatformInvitations/AGENTS.md` §mode |
| `Registration__Enabled` | `false` = kill switch, always Closed | true | default | `appsettings.json:292-302` |
| `Registration__AllowPublicSelfServiceInProduction` | acknowledgement for Open on Production | false | default | same |
| `Registration__Invitations__BaseUrl` | origin used in invite links (`<base>/invite#<token>`) | empty (falls back to `Auth:FrontendBaseUrl`) | observed `https://azoa.ardanova.com` | same |
| `Registration__Invitations__DefaultLifetimeHours`, `__MaxLifetimeHours` | invite lifetime | 168 / 720 | default | same |
| `Tenant__ClaimInvites__*` | tenant member claim links; `ReturnTokenToTenant` refused outside Dev/IntegrationTest | see file | default | `appsettings.json:2-5`, `Program.cs:2045` |

## Identity verification

| Key | Does | Default | Prod class | Source |
|---|---|---|---|---|
| `Kyc__Provider` | vendor adapter | `identomat` | observed `identomat` | `appsettings.json:189-190` |
| `Kyc__Identomat__CompanyKey`, `__ConfigId`, `__CallbackApiKey`, `__ReturnUrl` | vendor credentials and return URL | empty | secret / set | `appsettings.json` Kyc:Identomat |
| `Kyc__Identity__PersonKeySecret` | person-uniqueness key | empty | secret | `appsettings.json` Kyc:Identity |
| `Kyc__ApprovalValidityDays` | how long an approval stays current | 365 | default | `appsettings.json` Kyc |
| `Kyc__OperatorAttestation__Enabled`, `__DefaultLifetimeDays`, `__MaxLifetimeDays` | testing-only operator attestation | false / 30 / 90 | observed enabled | `Services/OperatorAttestation/AGENTS.md` §Settings |
| `Kyc__Didit__*`, `Kyc__Hosted__*`, `Kyc__VeriffApiKey` | alternative vendors | empty | unset | `appsettings.json` Kyc |

## Money and chain posture

| Key | Does | Default | Prod class | Source |
|---|---|---|---|---|
| `Blockchain__Mode` | `Live` or `Simulated` (global chain mode) | `Live` | default | `appsettings.json:428` |
| `Blockchain__DefaultNetwork` | `Devnet` / `Testnet` / `Mainnet` | `Devnet` | observed `Testnet` | `appsettings.json:430` |
| `Blockchain__Bridge__RealValueEnabled` | real-value bridging switch | false | observed false | `appsettings.json:552` |
| `Blockchain__Chains__0__Mainnet__IsEnabled` | mainnet endpoint | false | default | `appsettings.json:450-457` |
| `AZOA__WalletEncryptionKey` | at-rest key for node-held wallet keys (>= 32 chars) | empty | secret | `Services/Custody/CustodyModeResolver.cs:43`, `:93` |
| `AZOA__Algorand__PlatformMnemonic` (and Solana/Ethereum) | platform signing key per chain | empty | secret if used | `appsettings.json:95-107` |
| `CustodialAccounts__CustodyMode` | `Disabled` / `DevelopmentOnly` / `Platform` (alias `Node`) / `KmsHsm` (never available) | `Disabled` | observed `Platform` | `Services/Custody/CustodyModeResolver.cs:42-53` |
| `Fiat__Enabled`, `Fiat__Environment` | Stripe rail, `test` or `live` | false / `test` | observed `test` | `appsettings.json:324-340` |
| `Fiat__Test__SecretKey`, `__WebhookSecret`, `Fiat__Live__*` | Stripe credentials | empty | secret | same |
| `Reserve__*` | platform reserve chains and expected addresses | Algorand | default | `appsettings.json:308-323` |

Posture guard: operator attestation is refused when `RealValueEnabled`, Fiat `live`, mainnet, or a live Stripe key is present
(`Services/OperatorAttestation/AGENTS.md` §Posture).

## OIDC

| Key | Does | Default | Prod class | Source |
|---|---|---|---|---|
| `Oidc__Issuer` | issuer URL; equals the API custom domain | empty | observed `https://api.azoa.ardanova.com` | `appsettings.json:66-76` |
| `Oidc__FrontendBaseUrl` | where login/consent pages live | empty | set | same |
| `Oidc__PairwiseSecret` | pairwise `sub` derivation; rotating is a migration | empty | secret | `Services/Oidc/OidcSupport.cs:14`, `:59` |
| `Oidc__AccessTokenLifetime`, `__CodeLifetime`, `__KeyRotationInterval` | lifetimes | 10 min / 1 min / 30 d | default | `appsettings.json:66-76` |

## Frontend (`azoa-frontend`)

| Key | Does | Source |
|---|---|---|
| `API_URL` | server-side API origin (runtime) | `frontend/src/app/layout.tsx:101`, `deploy/railway/template.json` |
| `PUBLIC_ORIGIN` | exact accepted origin for operator writes (CSRF check) | `frontend/src/app/operator/AGENTS.md` §Same-origin check |
| `NEXT_PUBLIC_AZOA_OPERATOR_CONSOLE` | show operator navigation | `frontend/src/components/layout/sidebar.tsx:69` |

## Operations

| Key | Does | Default | Source |
|---|---|---|---|
| `RateLimiting__*` | in-memory per instance; run one API instance | enabled | `appsettings.json:111-143`, `docs/NODE-HOST.md:227-243` |
| `Reconciliation__Enabled` | background reconciliation sweep, single writer | true | `appsettings.json:144-153` |
| `Logging__LogLevel__Default` | single severity control | `Information` | `appsettings.json:6-9`, `RUNBOOK.md:201-215` |
| `Diagnostics__JsonlExceptionLogger__Enabled` | local exception log | off (on in the Production file) | `appsettings.Production.json:21-26` |
| `OpenTelemetry__Otlp__Endpoint` | trace export | unset | `RUNBOOK.md:201-215` |
| `DevKit__Enabled` | developer-tool pairing (test posture only) | true | `appsettings.json:171-181` |

**Verify:** after changing a key, redeploy, then `GET /health` is `200` and the relevant runbook's Verify step passes.
Check names on Railway with the dashboard or MCP `list-variables`; values of secret keys must never be pasted into a ticket, chat or log.
