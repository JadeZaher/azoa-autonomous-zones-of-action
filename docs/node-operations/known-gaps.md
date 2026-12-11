---
type: doc
scope: docs/node-operations
---

# Known gaps

Open risks, deferred work, and facts this handbook could not verify. Remove an item in the same change that closes it.

## Open risks (as observed on 2026-12-05 unless a path is given)

| # | Gap | Evidence | Revisit trigger |
|---|---|---|---|
| 1 | **Deploy pipeline mismatch.** `deploy/railway/DEPLOY.md` describes attested serial promotion with "no branch-connected production services"; the live services are branch-built from `main` and deploy in parallel. A merge is a production deploy with no gate | `deploy/railway/DEPLOY.md:25-39`, `:175`; Railway shows three services built from `main` | before real value, or before more than one operator merges |
| 2 | **Floating SurrealDB tag** `surrealdb/surrealdb:v3`; DEPLOY.md blocks a floating `v3` and targets an exact 3.2.0 image | `deploy/railway/DEPLOY.md:62`, `deploy/railway/surreal-contract.json` | before any storage maintenance or real value; pinning is a reviewed storage operation, not a casual edit |
| 3 | ~~`ASPNETCORE_ENVIRONMENT=Staging`~~ **closed 2026-12-05**: API runs as Production (deployment `e0b3b48b`), every guard re-checked first | [configuration.md](configuration.md#environment-production) | none |
| 4 | ~~Mail sender is a stub~~ **Closed 2026-12-05**: `Email:Provider=resend` sends real mail (`ResendEmailSender`); the stub remains the default | [onboarding-and-invitations.md](onboarding-and-invitations.md#email), `Services/Auth/AGENTS.md` §email | reopen if the provider is switched back to `stub` |
| 5 | **No spend path for system custodial wallets**; funds sent to them can be seen but not moved by AZOA routes | `Services/Custody/AGENTS.md` §system-wallets (Deferred) | when the step-up operator-principal follow-up lands |
| 6 | **Two mint paths exempt from KYC** (tenant allocation, token-mint bootstrap), owner decision pending | `Services/Custody/AGENTS.md` "KYC coverage of custodial minting" | before real value |
| 7 | **`ai-operator` is single-factor in practice** (key and TOTP seed together) | owner statement | before real value; see [ai-operator-governance.md](ai-operator-governance.md) section 9 |
| 8 | **Official F-Droid blocked** by the camera library's proprietary scanner (self-hosted F-Droid repo is live at `https://fdroid.azoa.ardanova.com/repo`) | [mobile-authenticator.md](mobile-authenticator.md); `azoa-authenticator/docs/release/FDROID.md` | when `expo-camera` ML Kit scanner is replaced with a FLOSS decoder |
| 9 | **Audit chain is tamper-evident, not tamper-proof**; no external signed checkpoint | `Services/NodeAdmin/AGENTS.md` §audit (Honest scope) | before real value |
| 11 | **Indexer txid observation (fixed)**: a confirmed txid lookup with a non-empty `next-token` was read as incomplete, so the testnet genesis stayed `Submitted` and the worker re-broadcast a confirmed transaction | [runbooks/platform-token-genesis.md](runbooks/platform-token-genesis.md); `Providers/Blockchain/AGENTS.md` §indexer-txid | resolved; watch other indexers |
| 10 | **Frontend and API deploy independently**; the site can briefly run against a different API revision | deploy-and-rollback | with item 1 |
| 12 | **Simulated rail has no reserve exchange or atomic exchange group**: one platform unit per network, kept on the live rail | `Providers/Blockchain/AGENTS.md` §simulated-rail | when per-chain platform units are designed |
| 13 | **Simulated rail ledger is in-process; single replica only while the rail is on**: balances and NFT ownership reset on restart; a second API replica would hold its own ledger | `Providers/Blockchain/AGENTS.md` §simulated-rail (Durability) | before scaling the API past one replica, or if test tenants need balances across deploys |
| 14 | **Two posture leniencies remain**: operator attestation ignores an enabled mainnet section with no URL; KYC manual simulation keeps its own Development + Simulated-mode rule. The rail and readiness use the strict evaluator | `Services/Posture/AGENTS.md` | when attestation or KYC behaviour is next changed deliberately |
| 15 | **Commercial receipts trust a caller-supplied `VerificationStatus`**: any non-simulated hash counts as "Verified" (pre-existing, not fixed here) | `Services/Commercial/CommercialPrimitivesService.cs:925` | before commercial receipts carry real value |
| 17 | **Node price history has no actor column**: who registered a price is stamped into the row's note (` [by admin:<id>]`) and logged, not a field; `tenant_price_schedule` is baselined, so a column is a forward migration | `Services/NodeAdmin/AGENTS.md` §node-price-schedule | when price history gets a console view |
| 18 | **A failed schema job does not stop the API deploy.** 2026-12-05: PR #70 edited three shipped `oidc_*` schema files in place; `azoa-schema` stopped on checksum mismatch and the connector routes returned 500 until a baseline + forward migration shipped. Now caught in CI (`scripts/check-schema-ledger.mjs`) and shown on `/health` (`schema-version`, Degraded), but the API still rolls out ahead of a failed schema | [runbooks/schema-job-failed.md](runbooks/schema-job-failed.md) | with item 1; promote `schema-version` to Unhealthy once rollouts are serial |
| 16 | **No end-to-end tenant-key test on the rail** (create fungible, allocate to two children, transfer over HTTP); the seams it uses are covered | `tests/AZOA.WebAPI.IntegrationTests/SimulatedRail/` | next change to allocation or the rail |

## Documentation drift found while writing this handbook

| Document | Says | Actually |
|---|---|---|
| `deploy/railway/DEPLOY.md:175` | no branch-connected production services | live services are branch-connected |
| `RUNBOOK.md:75-80` | digest-pinned images, serial rollout | branch-built, parallel |
| `docs/NODE-HOST.md:932-941` | do not register the mobile client in production yet; custom scheme refused | scheme is still refused, but the live client uses an https App Link redirect |
| `Services/NodeAdmin/AGENTS.md:76` | governance/operations/auditor read the wallet list | `Core/NodeAdminPermissions.cs:41-43` excludes `custody.wallets.read` from `Reads` |
| `docs/GO-TO-PROD.md` | production gates | deprecated by its own header; do not use for current operations |

## Unverified (could not be confirmed from code or docs in this pass)

- The healthcheck path configured on each live Railway service (the committed template says `/health` and `/api/health`).
- Rolling back by redeploying a previous Railway deployment for these Dockerfile services.
- The Railway MCP steps for re-adding a custom domain, and whether `retry-domain-certificate` helps a wedged certificate.
- Accepted `chain` values and defaults for `POST /api/operator/custody/wallets` (the request record is `chain`, `label`, `purpose`).
- The `source` values returned by `GET /api/kyc/status/summary` other than `invitation`.
- Cloudflare and Railway DNS specifics, the `_railway-verify` record format, certificate state, the mobile client id, Drive folder contents, and the state of the `ai-operator` bootstrap: owner statements, not checked here.
- `tools/azoa-node-mcp` (branch `feat/node-admin-mcp`): not on `main` when this was written; its tool names, env vars and allow-list are described in its own README once merged.
- `azoa-node` CLI profile for the API origin: documented behaviour only; no live login was run for this handbook.
- ~~Legacy `/mcp` is operator-only pending the public connector~~ **Closed**: the 7 internal tools are removed; `/mcp` is the public connector (`McpConnector:Enabled`, off by default; [connector guide](../connector/README.md)). With it off there is no MCP surface (flow test: `tests/AZOA.WebAPI.IntegrationTests/McpConnector/McpConnectorDisabledTests.cs`).
