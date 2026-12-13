---
type: spec
track: hosted-platform-economy_20261213
created: 2026-12-13
status: pending
related:
  - operator-ops-seamless_20261213
  - provider-boundary-conformance_20260727
---

# Hosted-platform economy

## Why
Vision (conductor/product.md "Vision"): a bank-operated node on which anyone launches an isolated platform
(own tokens, engines, treasuries, price schedules, on-ramp, users), while the operator keeps one node platform
token per (chain, network). Today the node assumes one platform (ArdaNova) and one platform asset (ARDA,
Algorand mainnet ASA 3811477642). Gap review: ArdaNova `.skate/golive-bugs.md` MP-1..MP-5.

## Hard constraint: ArdaNova is live
Every phase is **additive, flag-gated, default-preserving and reversible** until P7. Zero behaviour change
for ARDA on-ramp, exchange and genesis. Flags default off; with every flag off the node must be byte-for-byte
the current behaviour on the named regression gate.

## Method: expand -> migrate -> contract
- **Expand**: new fields/tables/indexes are optional or defaulted; new code paths behind a flag; old paths untouched.
- **Migrate**: idempotent, re-runnable backfill migrations (Persistence/SurrealDb/Migrations), run first on a
  restored copy of production data, with a verified backup taken before every prod run and a written rollback.
- **Contract** (P7 only): remove old paths/fields after evidence (gate green on prod copy + soak).
- Shipped `.surql` bytes are immutable (sha256 ledger `Persistence/SurrealDb/shipped-schema-ledger.json`, checked by
  `scripts/check-schema-ledger.mjs` in CI and `Observability/SchemaLedgerHealthCheck.cs` at runtime). Changing a
  shipped schema = copy to `CompatibilityBaselines/` + new `Migrations/` file; never edit in place.

## ARDA-unchanged regression gate (runs at the end of every phase, flags off AND on)
Named flow tests (create where missing in P0; drive the public HTTP seam, real Surreal, Simulated providers):
- `ArdaGenesis_IsIdempotent_AndResolvesSameAsa` - genesis state/create on the existing row resolves 3811477642-shaped row unchanged.
- `ArdaOnRamp_CardPayment_CreditsArda_FromOnRampPartition` - cleared payment -> lot -> ARDA credit, partition `on-ramp`.
- `ArdaExchange_Quote_And_Hold_PairsAgainstArda` - quote + hold wire plan identical to baseline.
- `ArdaNovaTenant_Authority_Unchanged` - owner-key and act_as_tenant child-credential decisions unchanged.
- `IntegrationContract_Responses_AreSupersetOfBaseline` - contract responses only gain fields.
Gate runs on the operator-ops P2 rehearsal harness against a prod-data copy (reference, not duplicated).

## Flags (all default false)
`HostedPlatforms:Enabled` (P2 entity reads), `HostedPlatforms:PlatformScopedTokens` (P3),
`HostedPlatforms:PlatformOnRamp` (P4), `HostedPlatforms:PlatformExchangePairs` (P5),
`Federation:ExportEnabled` (P6). P1 changes keying only and has no flag beyond the migration itself.

## Cross-cutting
- **Chain-generic**: no new Algorand literals; chain/network/asset identifiers come from provider families
  (Providers/Blockchain/AGENTS.md). Algorand const `PlatformTokenGenesis.ChainType` is removed in P1.
- **Federation-ready identifiers**: node_id (P0) + platform_id are stable, globally unique (prefix + ULID/UUID),
  never reused; any exported record is addressable as (node_id, platform_id, local id).
- **Authz**: every per-platform read/write passes through `Helpers/TenantAuthorityResolver.cs` (the only tenant
  authority entry point) extended with platform scope; no parallel resolver.
- **Reviews**: each phase has a writer, a separate reviewer and `/security-review` where money, keys or authz
  are touched (P1-P5, P7); verdicts recorded in metadata.json `review_ledger`.

## Phases
| Phase | Scope | Exit evidence |
|---|---|---|
| P0 prereqs | `Node:Id` config, stamped (additive field) into integration-contract responses and evidence; vision in product.md (done in this PR); create regression gate tests. Depends on operator-ops-seamless P2 rehearsal harness. | gate green; contract diff additive only |
| P1 platform token per (chain, network) | migration `REMOVE INDEX platform_token_network` (precedent `20261017_120000__remove_stale_ethereum_preparation_nonce_index.surql`); drop `[Index("platform_token_network")]` (PlatformToken.cs:18) via baseline+migration; replace network-only lookups (`ListForNetworkAsync`, PlatformTokenGenesis.cs:155, `GetStateAsync` :349-351) with (chain, network); remove const ChainType (:22). `platform_token_scope` UNIQUE(chain,network) already exists and is kept. | migration re-run twice on prod copy; ARDA row resolves identically |
| P2 platform entity | new `platform` table, separate from `user`; link existing ArdaNova tenant (`record<user>`) as platform #1 via backfill; dual-read (platform if present, else tenant) behind flag until migrated. | backfill idempotent; dual-read parity test |
| P3 per-platform tokens/prices/reserve | `platform_id` on fungible creation (FungibleTokenManager.cs:42-45 reserve-owner rule), `tenant_price_schedule` scope, reserve partitions namespaced per platform; **isolation suite**: platform A cannot price, mint, or read B. | isolation suite green; security review |
| P4 per-platform on-ramp | on-ramp lot records target asset + network (on_ramp_lot.surql has chain_type/asset_id, no network); settlement (OnRampSettlementHandler.cs:271-316) credits the platform's asset from its partition (OnRampOptions.cs:25); default remains ARDA/`on-ramp`. | ARDA on-ramp flow unchanged; platform B card flow |
| P5 per-platform exchange pairs | pair resolution in ReserveExchangeManager.cs:145,337-339 and ExchangeHoldWirePlan.cs:27-42 from a platform pair table; default pair stays vs ARDA. | ARDA wire plan byte-identical |
| P6 federation-ready ids + export | versioned export schema (JSON Schema, `v1`) for node/platform/token/price records keyed by (node_id, platform_id). Federation/peering itself out of scope. | schema validates prod-copy export |
| P7 contract | remove dual-read, old tenant-only paths, flags that became permanent; only after P1-P6 evidence + owner sign-off. Irreversible step. | owner sign-off recorded |

## Out of scope
Federation/peering, cross-node settlement, changing ARDA economics, new chains.

## Open owner decisions (not decided here)
- OD-1 platform onboarding: self-serve vs operator-approved.
- OD-2 who funds per-platform reserves and fees.
- OD-3 per-platform KYC configuration (inherit node vs own provider/config).
- OD-4 fee split node vs platform.
