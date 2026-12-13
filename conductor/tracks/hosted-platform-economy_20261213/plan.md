---
type: plan
track: hosted-platform-economy_20261213
---

# Plan

Each phase: writer lane -> separate reviewer -> `/security-review` (money/keys/authz) -> ARDA regression gate
(spec) on the rehearsal harness -> record verdict in metadata.json `review_ledger`. Re-verify partitions with grep at lane start.

## P0 prereqs
- [ ] Confirm operator-ops-seamless P2 rehearsal harness merged (PR #140); else block.
- [ ] `Node:Id` option (UUID; unset = omitted, warn, never fail startup); stamp `nodeId` additively into contract responses + evidence.
- [ ] Write the five named regression-gate flow tests; green on current main.
- [x] product.md vision section (this PR).

## P1 platform token per (chain, network)
- [ ] Baseline copy of platform_token.surql to CompatibilityBaselines; migration REMOVE INDEX platform_token_network (idempotent).
- [ ] Drop index attribute PlatformToken.cs:18; regenerate; update ledger via the ledger script.
- [ ] (chain, network) lookups behind `HostedPlatforms:ChainScopedTokenLookup`: PlatformTokenGenesis :155/:227/:319/:349-351, ReserveFungibleTokenMinter.cs:26, SurrealPlatformTokenStore.cs:53, fake PlatformTokenGenesisTests.cs:542; remove const ChainType (:22); explicit `PlatformToken:Chain` default Algorand.
- [ ] Parity assertion (flag off/on) in ArdaGenesis_IsIdempotent_AndResolvesSameAsa.
- [ ] Double-apply + reconcile golden pass; update Persistence/SurrealDb/AGENTS.md index tables (:149, :188-191).
- [ ] Written rollback = new forward migration DEFINE INDEX ... UNIQUE; preflight script on prod copy proves no network has rows on two chains (else schema job fails, health Degraded).
- [ ] Backup + run migration twice on prod copy; gate.

## P2 platform entity
- [ ] `platform_request` queue + lifecycle requested->approved/rejected->active; scopes platform.request / platform.approve; audit receipts.
- [ ] Request sources: action-graph flow rule (ActionManager/ActionGraphBundleManager) and platform holon creation (HolonManager); approval via operator-ops operator-action pattern incl. MCP.
- [ ] Approval-flow tests: unapproved cannot mint/price/on-ramp; rejected leaves no active platform; both sources reach the same queue.
- [ ] `platform` table with owner_tenant_id; resolver maps platform_id -> owner tenant Guid; TenantRoleAuthorizationHandler (:78-86) same mapping.
- [ ] Parity test owner-key + child-credential decisions flag off/on.
- [ ] (was) `platform` table (platform_id federation-ready); flag `HostedPlatforms:Enabled`.
- [ ] Backfill: ArdaNova tenant -> platform #1 (re-runnable). Dual-read resolver path in TenantAuthorityResolver.
- [ ] Parity test dual-read vs tenant-only; gate.

## P3 per-platform tokens / prices / reserve (BLOCKED on OD-2, OD-4)
- [ ] Optional `platform_id` on fungible creation, price schedule scope, reserve partition namespace.
- [ ] Isolation suite (A cannot price/mint/read B) through public seam; security review; gate.

## P4 per-platform on-ramp (BLOCKED on OD-2, OD-4)
- [ ] Isolation: A's payment never credited from B's partition.
- [ ] Additive `network` + target asset on on_ramp_lot (migration, backfill existing lots = ARDA/mainnet).
- [ ] Settlement credits platform asset from platform partition behind `HostedPlatforms:PlatformOnRamp`; default ARDA. Gate.

## P5 per-platform exchange pairs (BLOCKED on OD-2, OD-4)
- [ ] Isolation: A cannot resolve B's pair.
- [ ] Platform pair table; resolution behind flag; default ARDA pair. Gate (wire plan byte-identical).

## P6 federation-ready export
- [ ] Versioned export schema v1 + exporter behind `Federation:ExportEnabled`; validate on prod copy.

## P7 contract
- [ ] Evidence pack + owner sign-off; remove dual-read and old paths; final gate; irreversible.
