---
type: doc
scope: docs/node-operations
---

# Simulation and test postures

## What "Simulated" is

`Blockchain__Mode=Simulated` is a **global** chain mode. Every chain request is redirected to `SimulatedBlockchainProvider`, which never calls a node
or signer and returns deterministic synthetic results; every address and transaction hash carries the reserved `sim:` prefix
(`Providers/Blockchain/Simulated/SimulatedBlockchainProvider.cs:11-28`, `Providers/Blockchain/BlockchainProviderFactory.cs:269-274`).
It exists for development, tests and demos.

## What it is not, and how it is kept apart from a live node

| Guard | Effect | Source |
|---|---|---|
| Boot refusal in Production | `Blockchain:Mode=Simulated` refuses boot, **only when `IsProduction()`** (not on Staging) | `Providers/Blockchain/BlockchainProviderFactory.cs:162-172`, `Program.cs:149-150` |
| Platform custody | `Platform`/`Node` custody is unavailable while Simulated ("Node key custody requires a live blockchain mode") | `Services/Custody/CustodyModeResolver.cs:68-69`, `:132-133` |
| Simulated wallets | a `Simulated`-chain wallet is refused on any node not in Simulated mode | `Managers/WalletManager.cs:542-551` |
| Fiat live | `Fiat:Environment=live` refuses to boot while Simulated | `appsettings.json:326-328` (comment) |
| Operator attestation | allowed when Simulated or on Devnet/Testnet; refused on real-value posture | `Services/OperatorAttestation/AGENTS.md` §Posture |
| KYC mock/manual | allowed only in Development/Local/Test/CI/Testnet/IntegrationTest | `Services/Kyc/KycRuntimeSafety.cs:72` |

So on this node (Staging) the Production boot guard would **not** stop someone setting Simulated; the protection is that custody, wallet minting and
fiat-live each fail closed afterwards. Treat `Blockchain__Mode` as a never-touch variable ([ai-operator-governance.md](ai-operator-governance.md)).
The simulated-chain platform seed (`AZOA:Simulated:PlatformSeed`) is committed only in `appsettings.Development.json` and signs nothing real
(`Services/Custody/AGENTS.md` §simulated-platform-key).

## The posture this node runs (as observed on 2026-12-05)

| Dimension | Value |
|---|---|
| Chain | `Blockchain__Mode=Live`, `DefaultNetwork=Testnet`, Algorand; mainnet endpoint disabled; `Blockchain__Bridge__RealValueEnabled=false` |
| Fiat | `Fiat__Environment=test` (Stripe test mode) |
| Custody | `Platform`, wallet encryption key set |
| KYC | provider `identomat`; operator attestation enabled |
| Registration | `InviteOnly` |

In shipped config the `Devnet` and `Testnet` Algorand blocks point at the same Algonode testnet URLs (`appsettings.json:432-446`), so the distinction is the setting,
not the endpoint. Wormhole value flow needs a verified Guardian set that is not shipped for testnet (`docs/NODE-HOST.md` section 4,
`docs/GUARDIAN-SET-SETUP.md`); keep it off.

## What can be driven on testnet today, and by whom

| Activity | Principal | Notes |
|---|---|---|
| Read node state, audit, users, KYC, money reads | named admin with the read permission | `ai-operator` holds 7 read permissions |
| Create, rename, archive, transfer system custodial wallets | `custody-operator` or `node-owner`; legacy operator | fund by sending testnet ALGO to the address from outside AZOA |
| Issue unverified invitations | `invites.manage` | verified ones need `kyc.decide` |
| Recover or replay stuck financial events | `money.operate`, `recovery.operate` | recovery only; it does not start events |
| Operator-attest a member | `kyc.decide` (node-owner, compliance), legacy operator | testing only; refused on real-value posture |
| **Initiate** allocation, exchange, swap, checkout, payout | a member session (post-KYC) or a tenant API key | no operator principal can; tenant keys are minted by `tenants.keys.mint` (node-owner only, `NodeAdminRoutePermissions.cs:81`) |
| Developer workflows on the test network | member with Developer access via the DevKit MCP (`devkit/plugin`) | a separate, developer-identity server; refuses outside a test posture (`appsettings.json:172`) |
| Card payments | Stripe test cards (`4242...` family) against `Fiat__Test__*` | test mode only |

**To exercise a financial flow end to end**, create test data under a `zz-` name, with a member invited unverified and then operator-attested (if the owner
approves), or with a tenant key the owner mints; then use the member or tenant principal for the initiation. The AI operator does not initiate.

**Verify:** `GET /health` shows `real-value-configuration` healthy; `GET /api/operator/custody/status` reports custody available; none of the addresses you
created begin with `sim:`.
