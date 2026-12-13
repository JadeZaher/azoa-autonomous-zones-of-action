---
type: plan
track: hosted-platform-economy_20261213
---

# Plan

Each phase: writer lane -> separate reviewer -> `/security-review` (money/keys/authz) -> ARDA regression gate
(spec) on the rehearsal harness -> record verdict in metadata.json `review_ledger`. Re-verify partitions with grep at lane start.

## P0 prereqs
- [ ] Confirm operator-ops-seamless P2 rehearsal harness merged (PR #140); else block.
- [ ] `Node:Id` option (validated, stable); stamp `nodeId` additively into contract responses + evidence.
- [ ] Write the five named regression-gate flow tests; green on current main.
- [x] product.md vision section (this PR).

## P1 platform token per (chain, network)
- [ ] Baseline copy of platform_token.surql to CompatibilityBaselines; migration REMOVE INDEX platform_token_network (idempotent).
- [ ] Drop index attribute PlatformToken.cs:18; regenerate; update ledger via the ledger script.
- [ ] (chain, network) lookups in PlatformTokenGenesis (:155, :349-351); remove const ChainType (:22); chain from provider factory.
- [ ] Backup + run migration twice on prod copy; gate.

## P2 platform entity
- [ ] `platform` table (platform_id federation-ready); flag `HostedPlatforms:Enabled`.
- [ ] Backfill: ArdaNova tenant -> platform #1 (re-runnable). Dual-read resolver path in TenantAuthorityResolver.
- [ ] Parity test dual-read vs tenant-only; gate.

## P3 per-platform tokens / prices / reserve
- [ ] Optional `platform_id` on fungible creation, price schedule scope, reserve partition namespace.
- [ ] Isolation suite (A cannot price/mint/read B) through public seam; security review; gate.

## P4 per-platform on-ramp
- [ ] Additive `network` + target asset on on_ramp_lot (migration, backfill existing lots = ARDA/mainnet).
- [ ] Settlement credits platform asset from platform partition behind `HostedPlatforms:PlatformOnRamp`; default ARDA. Gate.

## P5 per-platform exchange pairs
- [ ] Platform pair table; resolution behind flag; default ARDA pair. Gate (wire plan byte-identical).

## P6 federation-ready export
- [ ] Versioned export schema v1 + exporter behind `Federation:ExportEnabled`; validate on prod copy.

## P7 contract
- [ ] Evidence pack + owner sign-off; remove dual-read and old paths; final gate; irreversible.
