---
type: runbook
scope: docs/node-operations
---

# Platform-unit genesis (testnet record and procedure)

The design, the decide-once rules and the refusal table live in [docs/PLATFORM-TOKEN-GENESIS.md](../../PLATFORM-TOKEN-GENESIS.md).
This page records what was done on this node and the exact call sequence. Owner (`platform.genesis`, node-owner) only;
every write needs a login from the last 10 minutes.

## What exists (Algorand Testnet, 2026-12-05)

| Field | Value | Source |
|---|---|---|
| Asset id | `778954680` | chain |
| Creation tx | `ZQRERI4C4U3XIU65XS2MWSY7FYKQMXRQFA3Q5ZF5CJ3JR3JDVBFA`, round 69930485 | chain |
| Name / unit | `Arda` / `ARDA` | `PlatformTokenGenesisDefaults` (`Services/Reserve/PlatformTokenGenesis.cs`) |
| Decimals | 2 | same |
| Total | 2,000,000,000 base units = 20,000,000.00 ARDA (a ceiling; circulating starts at 0) | same (`TotalBaseUnits`; `IntendedTotalBaseUnits` = 10^15 is the open mainnet choice, PLATFORM-TOKEN-GENESIS.md §1.1) |
| Creator, manager, reserve, freeze, clawback | all the platform reserve `SY6ZI4LSZAOSQUVFV77T3ROL6L5YFLLOGCGDH5VJF6SDNV3MXPC4AH3JHI` (= `Reserve__ExpectedAddresses__Algorand`) | D48 |
| default-frozen, URL, metadata hash | false, none, none | defaults |
| Node operation | fungible creation `fb18e4b7fbf712479d83c0b52d3332fca78f39be6c4f255546fe6cad6706167c` | node |
| Cost | 0.001 ALGO fee + 0.1 ALGO minimum-balance bump, paid by the reserve (funded with 10 testnet ALGO) | quote |

## Procedure (as `owner`, with `azoa-node api`)

1. `GET /api/admin/platform-token` → 404 `PLATFORM_TOKEN_NOT_GENESISED`.
2. `POST /api/admin/platform-token/genesis` `{"expectedNetwork":"Testnet","confirmIrreversible":true}` (empty definition = the defaults) → 202, operation `AwaitingConsent` with a quote. The definition is frozen from here.
3. `POST /api/admin/platform-token/creation/{id}/accept-quote` `{"version":<v>,"quoteId":"<quoteId>"}` → `Admitted`.
4. `POST .../creation/{id}/continue` `{"requestId":"<new guid>","version":<v>}` → `Submitted` with the transaction id.
5. `POST .../creation/{id}/refresh` until `Completed`; then `GET /api/admin/platform-token` returns the definition.
6. Verify on chain: `GET <algod>/v2/assets/<assetId>` (total, decimals, unit-name, and all five roles = reserve).

## Incident: confirmed on chain, stuck `Submitted` on the node

On 2026-12-05 step 5 failed: the asset was confirmed but the node stayed `Submitted`, `refresh` errored and the recovery
worker re-broadcast the confirmed transaction every sweep (algod 400 "transaction already in ledger"). Cause: the txid
lookup treated algonode's always-present `next-token` as "history incomplete". Fixed in code
(`Providers/Blockchain/AGENTS.md` §indexer-txid). Recovery path used: after the fix deployed, `refresh` of the SAME
operation (no new genesis, which the claim would refuse anyway). Never delete the `platform_token` row while an asset
exists on chain for its `genesis_operation_key`.
