---
type: directory-doc
---

# tools/azoa-sim-driver design notes

## Shape
`config.ts` (env only) -> `http.ts` (only place the key is attached; logs every call) -> `run.ts` (`Run.write/read`: ledger replay, dry-run, event cap, pacing, failure classification) -> `scenarios/*` (typed step sequences with read-back `verify`) -> `service.ts` (posture gate, run/status/cleanup) -> `cli.ts` / `mcp.ts`. Run directly with Node 24 type stripping; `erasableSyntaxOnly` keeps source strippable. `tsc --noEmit` is the typecheck.

## Decisions
- **Posture gate before anything** (`posture.ts: inspectPosture`): a refusal returns before any scenario code runs. Unknown fiat environment is a warning because the node does not expose it; live is a refusal.
- **Two idempotency layers.** Header key `zz-sim-<runId>-<scenario>-<step>` for routes that honour it (custodial PUT, allocation, exchange), plus the ledger for routes that do not (commercial). The ledger stores only ids, never secrets.
- **Cap semantics.** Event cap counts sent writes (preview POSTs and reads are free); the amount cap is checked before the request is built.
- **Failure kinds.** `reserve_not_funded`, `capped`, `auth`, `rate_limited` are fatal (end the whole composed run); `gated`, `unavailable`, `needs_member_session`, `failed` end only the current scenario. 403 from the node is reported verbatim, never retried.
- **No invented endpoints.** Child credentials (`POST /api/tenant/users/{id}/credential`, gated by `Tenant:DelegatedChildCredentials:Enabled`) cover only dapp deployment endpoints, so hold, DEX and commercial pay steps are marked "needs member session". Revisit when `[DelegatedChildCredential]` is added to those routes.
- **Observed on the production testnet node (2026-12-05):** the tenant key is stamped `tenant:provision,wallet:manage,kyc:read,kyc:submit` only (`ApiKeyController.CreateTenantKey`), so `token` (needs `token:create:sign`) and `allocate` (needs `units:issue`/`nft:mint`) are refused with 403 until the owner decides how to grant them.
- Fiat checkout: stops at the intent; `cs_live_` references abort. Stripe completion is human/Stripe-test-API work.

## Credential model and review hardening
- Principals: tenant key (provisioning, commerce, reads) and the self-issued on-chain key (signing scopes). `CallOptions.principal` picks the header; a missing on-chain key is a gated stop that says "run azoa-sim setup". The first-party session token exists only inside `setup` and is scrubbed like a key.
- Commercial pay/void act on records the caller OWNS (FindOwnedInvoiceAsync keys on the caller), so the tenant, as issuer, marks them Paid; no payer session is needed.
- Holds need a step-up approval header from an enrolled device (HoldCommandsController RequireStepUpAsync): not automatable, skipped.
- Ledger (`ledger.ts`): every mutation is read-modify-write with no await and an atomic unique-temp rename; rolling windows (`tryReserve`) check and reserve in one step; `claimToken` makes "create the token once" atomic; `pending` markers make non-idempotent writes reconcile by read-back before any re-send. State is namespaced by node origin + key id. All mutating tool calls run through `mutex.ts`.
- Ids from the node are validated (`ids.ts`) before storage and path use; read-backs compare with what the driver sent.
- Node text reaches output only via `untrusted.ts`; driver text and node text are separate fields (`note` vs `serverText`).
- Posture is re-read at each scenario and every 30s; fiat needs an explicit test value (unknown refuses the checkout scenario, non-test refuses everything); `networks.mainnet` must be present and fully disabled.

## Lock and chains
- `ledger.ts` lock: a lock is taken over ONLY when its holder pid is gone (`process.kill(pid, 0)`); elapsed time never counts, so a slow holder is never robbed. `AZOA_SIM_LOCK_STALE_MS` applies only to an unparsable lock; `AZOA_SIM_LOCK_CEILING_MS` (10 min) is the loud last resort for a wedged holder or recycled pid. Critical sections stay short and synchronous (no heartbeat is possible or needed).
- Tokens are per chain in the ledger (`token`/`tokenPending` for Algorand, `simToken`/`simTokenPending` for Simulated). Fungible-creation operation ids are 64-hex strings, not GUIDs; creations sit in `Submitted` until the node observes the transaction, so the token scenario polls `POST .../refresh` for up to a minute.

## Extending
Add a file in `scenarios/`, register it in `scenarios/index.ts`; put its gates in the header comment and `gates` object. Fake-node tests live in `test/fakeNode.ts`.
