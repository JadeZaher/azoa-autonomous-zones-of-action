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
`HostedPlatforms:ChainScopedTokenLookup` (P1 lookup change), `HostedPlatforms:Enabled` (P2 entity reads), `HostedPlatforms:PlatformScopedTokens` (P3),
`HostedPlatforms:PlatformOnRamp` (P4), `HostedPlatforms:PlatformExchangePairs` (P5),
`Federation:ExportEnabled` (P6). 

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

## Phase detail (critic revision 1)

**P0 Node:Id.** Format: UUID (`Node:Id`). Unset -> field omitted from responses and evidence (keeps the
superset gate green); never fails startup in P0 (warn only). Required-at-startup is a P7 candidate.

**P1 callers (all network-only, all switch to (chain, network) behind `HostedPlatforms:ChainScopedTokenLookup`):**
PlatformTokenGenesis.cs:155 (interface), :227, :319, :349-351; Services/Reserve/ReserveFungibleTokenMinter.cs:26;
Providers/Stores/Surreal/SurrealPlatformTokenStore.cs:53; test fake tests/AZOA.WebAPI.Tests/Services/Reserve/PlatformTokenGenesisTests.cs:542.
`ArdaGenesis_IsIdempotent_AndResolvesSameAsa` asserts parity: flag off vs on resolve the same row id, asset id and state.
- **Chain selection:** when several chains are configured, ARDA genesis chain is an explicit setting
  (`PlatformToken:Chain`) whose default is `Algorand`, i.e. today's behaviour; no inference from provider order.
- **Schema drift:** the regenerated `Generated/Schemas/platform_token.surql` is never applied. What deploys, and what
  the ledger records, is the baseline overlay (scripts/schema-ledger/lib.mjs:18-19; Observability/SchemaLedgerHealthCheck.cs:59):
  the shipped bytes in `CompatibilityBaselines/platform_token.surql` plus migration `REMOVE INDEX IF EXISTS platform_token_network ON platform_token`.
  That composed end state must match the regenerated model in composed reconcile; the double-apply gate (second pass
  `applied 0 ... evolved 0`, Persistence/SurrealDb/AGENTS.md:40,49) is the proof. Update the index tables in
  Persistence/SurrealDb/AGENTS.md (:149, :188-191).
- **Rollback (written):** shipped files are immutable, so the reverse is a NEW forward migration
  `DEFINE INDEX platform_token_network ON platform_token FIELDS network UNIQUE`, plus flag off. Guard: a preflight
  script, run against the prod copy before that migration ships, proving no network has rows on two chains. If a
  duplicate exists, DEFINE INDEX UNIQUE fails the schema job and health turns Degraded
  (Observability/SchemaLedgerHealthCheck.cs:44). Once a second-chain row exists, P1 is one-way.

**P2 authz design.** `TenantAuthorityResolver.ResolveAsync/Resolve` (:13, :36) take `Guid subjectTenantId`; platform_id is
prefix+ULID. Design: a `platform` row carries `owner_tenant_id` (Guid, the existing user row); the resolver maps
platform_id -> owner tenant Guid and then runs the unchanged decision, so ArdaNova (platform #1 -> its current tenant)
decides identically. `act_as_tenant` child credentials act under a platform only when their acting tenant equals the
platform's owner tenant (no new claim in P2). **Known limit:** in P2 any child credential of tenant X can act on every platform X owns (no per-platform scoping); per-platform credential scoping is a P3 candidate. `TenantRoleAuthorizationHandler` (Helpers/TenantAuthorityResolver.cs:78-86) resolves roles via the same mapping.
Parity test: owner-key and child-credential decisions identical with `HostedPlatforms:Enabled` off and on.

**P2 platform lifecycle (OD-1 decided by owner 2026-12-13: operator-approved).**
States `requested -> approved | rejected`, `approved -> active`; only `active` platforms exist for pricing, minting,
on-ramp or exchange. Request sources, both landing in ONE approval queue (`platform_request` table):
- a flow rule in the durable action-graph engine (Managers/ActionManager.cs, Managers/ActionGraphBundleManager.cs,
  Models/ActionGraphBundle.cs); operator-defined policy may auto-route or pre-screen, never auto-approve;
- creating a platform holon (Models/Holon.cs, Managers/HolonManager.cs, Interfaces/Stores/IHolonTypeRegistryStore.cs).
Who may request: any tenant holding scope `platform.request`. Approval: node operator with `platform.approve`, via
the operator-action pattern of track operator-ops-seamless_20261213, including the connector/MCP surface.
Every transition writes an audit receipt (who, when, source, decision, reason).
Approval-flow tests (Http seam): unapproved platform cannot mint, price or on-ramp; a rejected request leaves no
active platform; holon-created and flow-rule-created requests reach the same queue and approve identically.

**Isolation suite (P3-P5).** P3: A cannot price, mint or read B. P4: a payment for A is never credited from B's
reserve partition. P5: A cannot resolve or quote against B's pair.

**Blocked:** P3-P5 on OD-2 and OD-4.

**Accepted chain-specific residue:** test-only chain constants such as
tests/AZOA.WebAPI.IntegrationTests/Http/Infrastructure/CreditableNodeEdge.cs:38 stay; production code gets no new chain literals.

## Out of scope
Federation/peering, cross-node settlement, changing ARDA economics, new chains.

## Owner decisions
- OD-1 DECIDED 2026-12-13: operator-approved (see P2 lifecycle).

Open:
- OD-2 who funds per-platform reserves and fees.
- OD-3 per-platform KYC configuration (inherit node vs own provider/config).
- OD-4 fee split node vs platform.
