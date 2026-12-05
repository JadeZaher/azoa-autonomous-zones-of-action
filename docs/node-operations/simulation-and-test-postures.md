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
| Boot refusal in Production | `Blockchain:Mode=Simulated` refuses boot, **only when `IsProduction()`** (keyed on the environment name) | `Providers/Blockchain/BlockchainProviderFactory.cs:162-172`, `Program.cs:149-150` |
| Platform custody | `Platform`/`Node` custody is unavailable while Simulated ("Node key custody requires a live blockchain mode") | `Services/Custody/CustodyModeResolver.cs:68-69`, `:132-133` |
| Simulated wallets | a `Simulated`-chain wallet is refused unless the node is in Simulated mode or serves the simulated rail (below) | `Managers/WalletManager.cs` (`RefuseSimulatedChainOffSimulatedNode`) |
| Simulated rail | `Blockchain:SimulatedRail:Enabled=true` refuses boot on any real-value posture, and every Simulated-chain call re-checks the posture | `Providers/Blockchain/SimulatedRail.cs`, `Program.cs` (`SimulatedRail.GuardStartup`) |
| Fiat live | `Fiat:Environment=live` refuses to boot while Simulated | `appsettings.json:326-328` (comment) |
| Operator attestation | allowed when Simulated or on Devnet/Testnet; refused on real-value posture | `Services/OperatorAttestation/AGENTS.md` §Posture |
| KYC mock/manual | allowed only in Development/Local/Test/CI/Testnet/IntegrationTest | `Services/Kyc/KycRuntimeSafety.cs:72` |

The Production boot guard depends on the environment name; beyond it, the protection is that custody, wallet minting and
fiat-live each fail closed afterwards. Treat `Blockchain__Mode` as a never-touch variable ([ai-operator-governance.md](ai-operator-governance.md)).
The simulated-chain platform seed (`AZOA:Simulated:PlatformSeed`) is committed only in `appsettings.Development.json` and signs nothing real
(`Services/Custody/AGENTS.md` §simulated-platform-key).

## The simulated rail: Simulated beside the live rails

`Blockchain__SimulatedRail__Enabled=true` serves the `Simulated` chain as an extra rail on a Live node. Only requests that
name chain `Simulated` go to `SimulatedBlockchainProvider`; Algorand keeps its live provider, Platform custody stays on, and
`Blockchain__Mode` stays `Live` (never flip it). Design and invariants: `Providers/Blockchain/AGENTS.md` §simulated-rail.

| Property | Behaviour |
|---|---|
| Default | off (`appsettings.json`); a Simulated-chain request answers `SIMULATED_RAIL_DISABLED` |
| Posture gate | the strict real-value evaluator (`Services/Posture/RealValuePosture.cs`): mainnet default network or ANY enabled mainnet section (URL or not), `Fiat:Environment=live`, a live commerce key, or `Blockchain:Bridge:RealValueEnabled=true` refuses. At boot: the host stops. At use: `SIMULATED_RAIL_REAL_VALUE_POSTURE` |
| What runs | custodial and system wallets on chain `Simulated`, fungible creation, mint/transfer/burn, allocation, NFTs, Simulated-to-Simulated bridge |
| What is refused | any bridge leg pairing Simulated with another chain (`SIMULATED_RAIL_CROSS_RAIL`); platform-token genesis on Simulated (the node's one platform unit stays on the live rail, so fiat, payouts and reserves never touch sim value); reserve exchange and the atomic exchange group (they need that platform unit on Simulated) |
| Restart | wallets and token rows persist; balances read `0` and NFT ownership reads absent until re-issued; fungible creation re-submits. One API replica only |
| Rate limit | simulated wallet mints per user and simulated mints per account: `Blockchain__SimulatedRail__RateLimit__PermitsPerMinute` (default 30), refusal `SIMULATED_RAIL_RATE_LIMITED` |
| Labels | responses carry `simulated: true` (wallet, allocation, fungible, NFT, portfolio, analytics, treasury destination) |
| Health | `GET /health` entry `simulated-rail`: Healthy "disabled" / Healthy "enabled; posture test-network; ledger since ..." / Degraded "switched on but refused" |

**Operator steps after deploy (a: the simulated rail).**

1. Confirm the posture first: the operator-attestation status reads `test-network`, and none of `Fiat__Environment=live`,
   `Commerce__Stripe__Live__RestrictedKey`, `Blockchain__Bridge__RealValueEnabled=true` or an enabled Algorand mainnet
   endpoint is set. Any of them makes the next step stop the API at boot.
2. Set `Blockchain__SimulatedRail__Enabled=true` and redeploy.
3. For fungible creation on Simulated: set `AZOA__Simulated__PlatformSeed` to the seed whose derived address equals the
   existing `Reserve__ExpectedAddresses__Simulated` (a mismatch refuses the reserve); `Reserve__Chains` already lists
   Simulated.
4. For NFTs on Simulated: add a zero-fee `NftFees__Policies__<n>__*` entry with `ChainType=Simulated`,
   `Network=Testnet`, `Revision=1`, every `*NativeBaseUnits=0`.
5. Verify: `GET /health` shows `simulated-rail` Healthy and `real-value-configuration` Healthy; a custody operator creates a
   `zz-` system wallet with `chain: "simulated"` (address starts `sim:simulated:`) and an Algorand one still works.
6. Roll back by unsetting the variable; sim rows remain, labelled by chain and `sim:` addresses.

**Operator steps (b: Algorand testnet platform-token genesis).** Already performed on 2026-12-05 (asset `778954680`); record
and call sequence: [runbooks/platform-token-genesis.md](runbooks/platform-token-genesis.md). It is independent of (a): genesis is
irreversible, the node holds one platform unit per network, and with the rail on, a genesis request naming chain `Simulated` is
refused (`SIMULATED_RAIL_CROSS_RAIL`), so the Testnet unit stays on Algorand. Verify with `GET /api/admin/platform-token`
(node-owner): `definition.chainType` is `Algorand`, `assetId` is `778954680`.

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
