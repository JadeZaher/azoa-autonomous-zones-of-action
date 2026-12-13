---
type: spec
track: operator-ops-seamless_20261213
created: 2026-12-13
status: pending
related:
  - node-operator-connector_20261213
---

# Operator ops seamless (guided, self-verifying consequential actions)

## Why

ARDA genesis went live (asset 3811477642, round 67850215) only after a chat-assisted session. The retro
(F-1..F-12) shows the operator relied on chat for state, links and recovery. F-1..F-4 were fixed (#131, #132, #138,
#139). F-5..F-12 are still open. The same problems will come back on every other irreversible operator action
unless the fixes become one reusable pattern.

## Goal

Every consequential or irreversible operator action runs as one guided, self-verifying flow. It works the same from
the operator console and from AI harnesses through the node-operator connector (track
`node-operator-connector_20261213`). Chain-generic per `Providers/Blockchain/AGENTS.md`: no Algorand-only nouns in
the pattern contract. Explorer links and verification come from the chain module.

## The operator action pattern (contract)

1. **Preview**: a server-side simulation that returns exactly what will happen: definition, fees, signer, target
   network, and irreversibility flags. It also returns `serverStateVersion` (R4, connector track). It has no side
   effects.
2. **Single typed confirmation**: one confirm step where the operator retypes the key values (as #138 does). Inline
   validation hints appear for every disabled control, for example "reason needs 12+ characters (has 5)".
3. **Server-driven run**: there is one auth check at the start (recent session or connector action ticket) and no
   second clock (closes F-3 for good). The server owns sequencing after that.
4. **Resumable and idempotent**: the run is keyed by an operation id (rail `RequestKey` → `OperationId`, R5). Re-POST
   or a reload re-attaches to the run and never starts a second one.
5. **Long-running progress**: the UI and the tool get a run id right away and then poll or stream status. When a run
   goes past the BFF timeout, the UI shows "still in progress" and re-attaches automatically (F-12).
6. **On-chain verification**: the server reads the chain back (asset params, tx confirmation round) and compares it
   with the preview before it reports success.
7. **Receipt**: a stored, viewable summary of what was intended, what was observed on chain, explorer links from the
   chain module, and who ran it and when (F-11).
8. **Refusals link to the blocker**: every 4xx carries a stable `code`, the full untruncated message, and
   `blocking: {kind, id, href}` (F-5, F-7). The text never tells the operator to edit DB rows.
9. **Session expiry**: a 401/403 caused by session recency becomes "sign in again and resume". The draft and run id
   survive the sign-in (F-10).
10. **Rehearsal mode**: the same flow runs against devnet/localnet, and mainnet can require a recorded passing
    rehearsal of the same definition digest (F-9).
11. **No superseded paths**: each adoption deletes the old multi-step endpoints and MCP tools (F-8).

## Scope

- P1 genesis polish: F-5, F-6, F-7, F-8, F-10, F-11, F-12.
- P2 rehearsal harness: F-9.
- P3 apply the pattern to the next consequential operations. The candidates found in code are listed below; P3 starts
  by ranking them.
  - key rotation `Controllers/KeyRotationController.cs` (`POST rotate`)
  - platform token partitions `Controllers/Admin/PlatformTokenController.cs` (`POST partitions`) and the reserve
    (`Services/Reserve/PlatformReserveService.cs`)
  - project treasury close `Controllers/Admin/ProjectTreasuryController.cs` (`POST close`)
  - fiat event replay `Services/Fiat/FiatEventOperatorController.cs` (`POST {id}/replay`) and payout void
    `Controllers/FiatPayoutController.cs`
  - custody custodian transfer (manifest `custody_wallet_transfer_custodian`, `Services/Custody/`)
- P4 connector exposure and e2e: pattern actions become `preview`/`confirm`/`status` tool triples in
  `tools/node-admin-tools/manifest.json`, gated by the connector's per-action ticket.

## Non-goals

- New chains, or changes to RBAC and the connector auth model (owned by the connector track).
- Redesigning non-consequential read pages.

## Acceptance (binding)

- No retro item F-5..F-12 can be reproduced on the genesis page or through the connector.
- Every adopted action passes a shared contract test suite (preview has no side effects, double confirm runs once,
  resume after restart, verification mismatch fails closed, refusal carries `blocking.href`).
- Superseded endpoints return 404 and their MCP tools are gone from the manifest.
- Mainnet genesis can be configured to require a passing rehearsal receipt.
- UI follows `C:\Users\atooz\.gemini\UI-UX-guidance.md`: the irreversible action is visually last and alone, the
  discard/recovery path comes before it, and no explanatory copy stands in for layout.
