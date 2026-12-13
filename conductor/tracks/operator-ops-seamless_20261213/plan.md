---
type: plan
track: operator-ops-seamless_20261213
created: 2026-12-13
status: pending
---

# Plan: operator ops seamless

Style: `conductor-okf:code-styleguides` and `conductor/workflow.md`. Every phase has a writer pass, a separate
adversarial reviewer (`/code-review high`), and `/security-review`, which is required here because every phase
touches money or keys. The verdict goes in `metadata.json` → `review_ledger`. There is one test sweep at the end of
each phase.

## P0: pattern contract (short)
- [ ] Write `Services/OperatorActions/AGENTS.md`: preview/confirm/run/status/receipt contract, refusal shape
      `{code, message, blocking:{kind,id,href}}`, run state machine, idempotency key = OperationId.
- [ ] Shared contract test kit (table-driven over adopters) in `tests/AZOA.WebAPI.IntegrationTests/OperatorActions/`.
- [ ] Review: critic pass on the contract before P1.

## P1: genesis polish (F-5, F-6, F-7, F-8, F-10, F-11, F-12)
- [ ] F-5/F-7: refusal envelope on genesis errors. DEFINITION_FROZEN links to the frozen operation, the message is
      not truncated, and no text mentions DB rows.
- [ ] F-6: the page puts discard first, hides the Create input while a claim is being discarded, and shows an inline
      min-length hint.
- [ ] F-8: remove `quote`, `accept-quote`, `authorize-and-accept`, `continue`
      (`PlatformGenesisRecoveryController.cs:46-74`) and the MCP tools `platform_genesis_authorize_accept` and
      `platform_genesis_continue`. Update `docs/PLATFORM-TOKEN-GENESIS.md`.
- [ ] F-12: `confirm` returns a run id at once. Status endpoint. The UI polls and re-attaches on reload or timeout.
- [ ] F-11: verification read-back and a receipt panel with chain-module explorer links.
- [ ] F-10: a shared operator-console fetch wrapper turns recency 401/403 into a sign-in-and-resume modal that keeps
      the draft.
- [ ] Flow tests: preview → confirm → status → receipt. Double confirm. Frozen refusal href. Removed endpoints 404.

## P2: rehearsal harness (F-9)
- [ ] Localnet in CI (extend `tools/dev-node` and a workflow) runs the full genesis flow against a real chain.
- [ ] A devnet rehearsal mode in the console records a rehearsal receipt keyed by the definition digest.
- [ ] Optional mainnet gate: require a passing rehearsal receipt for the same digest (config flag, default on for
      mainnet).

## P3: adopt the pattern for the next consequential operations
- [ ] Rank the candidates by irreversibility × frequency: key rotation, partitions/reserve, treasury close, fiat
      replay/void, custody custodian transfer. The owner confirms the top 2-3.
- [ ] Per adopter: preview, single confirm, run/status, verification, receipt, refusal links, removal of superseded
      endpoints.
- [ ] Each adopter joins the contract test kit.

## P4: connector exposure + e2e
- [ ] Manifest: each adopter exposes `<op>_preview`, `<op>_confirm` (per-action ticket, consequential class),
      `<op>_status`. Receipts are readable.
- [ ] Remote and stdio parity from the shared manifest (connector D5).
- [ ] E2E from the harness against the dev node: genesis rehearsal plus one P3 adopter, including session-expiry
      resume and timeout re-attach.

## Risks
- Removing endpoints breaks existing harness scripts. Mitigation: check the manifest diff in the same PR.
- Verification read-back depends on chain module capabilities. Add to the chain module interface; do not branch on
  the chain in the service.
