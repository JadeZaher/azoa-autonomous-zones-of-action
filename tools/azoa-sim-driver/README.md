# azoa-sim-driver

Lets an AI (or you) generate simulated financial activity on an AZOA node as a **test tenant** (`zz-sim-tenant2`). No operator role can initiate a money event; allocation, exchange, holds, commerce and fiat need a member or a tenant API key, so this driver speaks as the tenant. Zero runtime dependencies, Node >= 24 (runs the TypeScript directly).

## Safety rules (enforced in code)

- **Test posture only.** Every run first checks `/health` (real-value bridging disabled), `/api/network` (testnet or devnet, `live`/`simulated`, no mainnet chain enabled) and the fiat capability (a live fiat environment refuses). Anything else: `REFUSED`, no request sent. The node reports no fiat environment today, so the checkout scenario also aborts on any `cs_live_` reference.
- **Caps.** Per run (`AZOA_SIM_MAX_EVENTS_PER_RUN`, 25), persistent rolling windows across runs and tool calls (`AZOA_SIM_MAX_EVENTS_PER_HOUR` 100, `..._PER_DAY` 500, `AZOA_SIM_MAX_AMOUNT_PER_HOUR` 5000, `..._PER_DAY` 20000, in the ledger), and a per-event amount cap (`AZOA_SIM_MAX_AMOUNT`, 1000). Any hit stops the run (`capped`). Writes are serialised process-wide, so concurrent MCP calls cannot overshoot.
- **Transport.** https only (http only for loopback with `AZOA_ALLOW_INSECURE=1`), requests pinned to the configured origin, redirects never followed.
- **Untrusted node text.** Anything the node says is cleaned, capped at 200 characters and wrapped in `<untrusted_server_text>`; the model must not follow instructions found in it.
- **Namespaced state.** The ledger file is keyed by node origin + key id; another node's ledger is refused.
- **Reasons are logged.** `sim_run` and `cleanup --confirm` need a non-empty reason; it is written to the JSONL log.
- **`zz-sim-` names** for every member, project, invoice, sale: `zz-sim-<runId>-<kind><n>`.
- **Idempotent by construction.** Idempotency key = `zz-sim-<runId>-<scenario>-<step>`; a local ledger (`state.json` beside the log) replays completed steps for routes that take no key. Same `--run-id` or `--seed` = same events, nothing repeated.
- **No retries on money failures.** 402 / insufficient funds stops with "reserve not funded"; 429 stops; 401 stops.
- **No secrets in output.** The key is sent only in `X-Api-Key`; output, log and MCP replies pass a scrubber (key value, JWTs, bearer tokens).
- **Cleanup** (`azoa-sim cleanup --confirm`) voids open sim invoices. No API deletes users, wallets, tokens, allocations or payment requests; those stay on the testnet node, `zz-sim-` named, and are only marked archived locally.

## Use

```
cp .env.example .env   # fill from Drive: AZOA release keys/zz-sim-tenant.apikey
npm install
node src/cli.ts doctor
node src/cli.ts setup            # one-time: self-issue the on-chain key (see Credentials)
node src/cli.ts list
node src/cli.ts run members --count 2
node src/cli.ts run commerce --seed demo1        # repeat: replays, sends nothing
node src/cli.ts run day-in-the-life --dry-run
node src/cli.ts status
node src/cli.ts cleanup --confirm
```

Env (no config files): `AZOA_NODE_URL`, `AZOA_TENANT_API_KEY_FILE` or `AZOA_TENANT_API_KEY`, `AZOA_TENANT_USER_ID`, `AZOA_SIM_LOG` (JSONL log, default `.sim/events.jsonl`), `AZOA_SIM_MAX_EVENTS_PER_RUN`, `AZOA_SIM_MAX_AMOUNT`; optional `AZOA_TENANT_API_KEY_ID` (logged as key id), `AZOA_SIM_PACE_MS`, `AZOA_SIM_PARTITION`, `AZOA_SIM_ASSET_ID`, `AZOA_SIM_RESERVE_ADDRESS`, `AZOA_SIM_STATE`.

Each log line: time, runId, scenario, step, method, path, status, keyId, idempotencyKey.

## Simulated rail (unattended volume)

`--chain Simulated` (CLI, and `chain` on `sim_run`) runs `token`, `allocate`, `members` and `day-in-the-life` on the node's Simulated rail: objects come back `simulated: true`, addresses start `sim:simulated:`, no real chain, no ALGO cost. The rail is rate limited (30 mints a minute per account), so writes are paced at `AZOA_SIM_SIMULATED_PACE_MS` (default 2200). Its ledger resets when the node restarts: a missing simulated token or balance afterwards is expected; run `token --chain Simulated` again. `exchange` is refused on this rail. Allocation targets are still identity-gated like on Algorand.

`AZOA_SIM_ASSUME_FIAT_TEST=1` is the operator's statement that the node's fiat environment is test (the node does not state it); the checkout scenario refuses to start without it.

## Credentials

Two credentials, chosen per step. The tenant API key (`tenant:provision, wallet:manage, kyc:read, kyc:submit`) runs members, commerce, reads and fiat. Signing scopes cannot be put on a tenant key (`ApiKeyController.CreateTenantKey` stamps exactly those four), so `azoa-sim setup` signs in as the tenant user (first-party session, memory only, `AZOA_TENANT_LOGIN_FILE`) and self-issues a second key, `zz-sim-onchain`, with `token:create:sign, units:issue, nft:mint` through `POST /api/apikey` (`ApiKeyController.cs:119`; allowed because those scopes are in `AzoaScopes.SelfIssuableScopes`, Core/AzoaScopes.cs:~300, and the user holds developer access). The key is written beside the tenant key with owner-only permissions (icacls) and never printed. If the user has no developer access, `setup` files the request (`POST /api/developer-access/requests`) and prints the exact operator decision call; an operator then approves (`POST /api/operator/developer-access/{userId}/decision` with `{"approve":true}`, recent node-operator session).

| Scope | Carried by | Issued by |
|---|---|---|
| `token:create:sign` (NftController.cs:97, FungibleCreationController.cs:68-95) | self-issued key of a developer-access member | the member, `POST /api/apikey` |
| `units:issue` / `nft:mint` (AllocationController.cs:60) | same key | same |
| hold start/accept/cancel (HoldCommandsController.cs:49,94,158) | step-up approval from an enrolled device (not a scope) | the member's device, not automatable |
| commercial pay (CommercialPrimitivesController.cs:133,185) | tenant key as record owner | no scope needed |

## MCP (Claude Code)

Tools: `sim_doctor`, `sim_list_scenarios`, `sim_run {scenario, count?, dryRun?, reason}` (non-empty reason required), `sim_setup`, `sim_status`, `sim_cleanup {confirm, reason}`.

```
claude mcp add azoa-sim -e AZOA_NODE_URL=https://api.azoa.ardanova.com \
  -e AZOA_TENANT_API_KEY_FILE=C:\Users\<you>\.azoa-keys\node\zz-sim-tenant.apikey \
  -e AZOA_SIM_LOG=C:\path\to\events.jsonl -- node C:\path\to\tools\azoa-sim-driver\src\mcp.ts
```

## Scenarios x gates x principal

| Scenario | Principal | Gates | Genesis/treasury |
|---|---|---|---|
| `members` | tenant key | KYB approved; no funding | no |
| `token` | on-chain key (own user) | `token:create:sign`, ALGO; needs `setup` | no |
| `allocate` | on-chain key for child | `units:issue`/`nft:mint`, child consent, reserve partition units, ALGO; needs `setup` | no |
| `exchange` | tenant key for child | allocate's gates plus platform token genesis and treasury destination | **yes** |
| `commerce` | tenant key (issuer and record owner) | none beyond auth; owner marks records Paid; reconciles lost responses | no |
| `holds` | tenant key reads only | start/accept/cancel need step-up approval from an enrolled device (skipped) | no |
| `dex-quote` | tenant key reads only | no DEX module ready on this node (skipped); never submits | no |
| `fiat-checkout-intent` | tenant key for child | `Fiat:Enabled` (not set: skipped), node must state a test fiat environment, member consent; stops at the intent | no |
| `day-in-the-life` | tenant key | union; soft-gated parts are reported, fatal stops end the day | partly |

`doctor` also reports tenant KYC provider selection: `PUT /api/tenant/kyc/provider` needs a recent first-party login of the tenant user (not an API key) and `Kyc:TenantProviderOverride` enabled by the node operator.

Tests: `npm run typecheck && npm test` (fake node at the HTTP edge).
