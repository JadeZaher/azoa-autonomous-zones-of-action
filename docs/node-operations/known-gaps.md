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
| 8 | **Official F-Droid blocked** by the camera library's proprietary scanner; self-hosted F-Droid repo not yet published | owner statement | when distribution starts |
| 9 | **Audit chain is tamper-evident, not tamper-proof**; no external signed checkpoint | `Services/NodeAdmin/AGENTS.md` §audit (Honest scope) | before real value |
| 11 | **Indexer txid observation (fixed)**: a confirmed txid lookup with a non-empty `next-token` was read as incomplete, so the testnet genesis stayed `Submitted` and the worker re-broadcast a confirmed transaction | [runbooks/platform-token-genesis.md](runbooks/platform-token-genesis.md); `Providers/Blockchain/AGENTS.md` §indexer-txid | resolved; watch other indexers |
| 10 | **Frontend and API deploy independently**; the site can briefly run against a different API revision | deploy-and-rollback | with item 1 |
| 11 | **Simulated rail has no reserve exchange or atomic exchange group**: one platform unit per network, kept on the live rail | `Providers/Blockchain/AGENTS.md` §simulated-rail | when per-chain platform units are designed |
| 12 | **Simulated rail ledger is in-process**: balances and NFT ownership reset on restart; more than one API replica would split it | `Providers/Blockchain/AGENTS.md` §simulated-rail (Durability) | before scaling the API past one replica, or if test tenants need balances across deploys |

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
- Legacy `/mcp` is operator-only pending the public connector. `Mcp/McpServerSetup.cs` maps it with the `Operator` policy; member login JWTs and API keys get 403. Its 7 internal tools are unaudited and are not a public surface (flow test: `tests/AZOA.WebAPI.IntegrationTests/Mcp/McpOperatorOnlyTests.cs`).
