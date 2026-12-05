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

## Extending
Add a file in `scenarios/`, register it in `scenarios/index.ts`; put its gates in the header comment and `gates` object. Fake-node tests live in `test/fakeNode.ts`.
