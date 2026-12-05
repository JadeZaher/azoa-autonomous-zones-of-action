# azoa-sim-driver

Lets an AI (or you) generate simulated financial activity on an AZOA node as a **test tenant** (`zz-sim-tenant2`). No operator role can initiate a money event; allocation, exchange, holds, commerce and fiat need a member or a tenant API key, so this driver speaks as the tenant. Zero runtime dependencies, Node >= 24 (runs the TypeScript directly).

## Safety rules (enforced in code)

- **Test posture only.** Every run first checks `/health` (real-value bridging disabled), `/api/network` (testnet or devnet, `live`/`simulated`, no mainnet chain enabled) and the fiat capability (a live fiat environment refuses). Anything else: `REFUSED`, no request sent. The node reports no fiat environment today, so the checkout scenario also aborts on any `cs_live_` reference.
- **Caps.** `AZOA_SIM_MAX_EVENTS_PER_RUN` (default 25) bounds state-changing calls per run; `AZOA_SIM_MAX_AMOUNT` (default 1000 base units) bounds each amount. Hitting either stops the run (`capped`).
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
node src/cli.ts list
node src/cli.ts run members --count 2
node src/cli.ts run commerce --seed demo1        # repeat: replays, sends nothing
node src/cli.ts run day-in-the-life --dry-run
node src/cli.ts status
node src/cli.ts cleanup --confirm
```

Env (no config files): `AZOA_NODE_URL`, `AZOA_TENANT_API_KEY_FILE` or `AZOA_TENANT_API_KEY`, `AZOA_TENANT_USER_ID`, `AZOA_SIM_LOG` (JSONL log, default `.sim/events.jsonl`), `AZOA_SIM_MAX_EVENTS_PER_RUN`, `AZOA_SIM_MAX_AMOUNT`; optional `AZOA_TENANT_API_KEY_ID` (logged as key id), `AZOA_SIM_PACE_MS`, `AZOA_SIM_PARTITION`, `AZOA_SIM_ASSET_ID`, `AZOA_SIM_RESERVE_ADDRESS`, `AZOA_SIM_STATE`.

Each log line: time, runId, scenario, step, method, path, status, keyId, idempotencyKey.

## MCP (Claude Code)

Tools: `sim_doctor`, `sim_list_scenarios`, `sim_run {scenario, count?, dryRun?, reason}` (non-empty reason required), `sim_status`, `sim_cleanup {confirm}`.

```
claude mcp add azoa-sim -e AZOA_NODE_URL=https://api.azoa.ardanova.com \
  -e AZOA_TENANT_API_KEY_FILE=C:\Users\<you>\.azoa-keys\node\zz-sim-tenant.apikey \
  -e AZOA_SIM_LOG=C:\path\to\events.jsonl -- node C:\path\to\tools\azoa-sim-driver\src\mcp.ts
```

## Scenarios x gates x principal

| Scenario | Principal | Gates | Genesis/treasury |
|---|---|---|---|
| `members` | tenant key | KYB approved; no funding | no |
| `token` | tenant key | needs signing scope `token:create:sign` (tenant key is not issued it: 403), ALGO | no |
| `allocate` | tenant key for child | key scope `units:issue`/`nft:mint` (not on the tenant key: 403), child consent, reserve partition units, ALGO | no |
| `exchange` | tenant key for child | allocate's gates plus platform token genesis and treasury destination | **yes** |
| `commerce` | tenant key (issuer); children are subjects | none beyond auth; pay steps skipped (need payer session) | no |
| `holds` | tenant key reads only | start/accept/cancel need member signing credential + step-up (skipped) | no |
| `dex-quote` | tenant key reads only | no DEX module ready on this node (skipped); never submits | no |
| `fiat-checkout-intent` | tenant key for child | `Fiat:Enabled` (not set: skipped), member consent; stops at the intent for Stripe test mode | no |
| `day-in-the-life` | tenant key | union; soft-gated parts are reported, fatal stops end the day | partly |

`doctor` also reports tenant KYC provider selection: `PUT /api/tenant/kyc/provider` needs a recent first-party login of the tenant user (not an API key) and `Kyc:TenantProviderOverride` enabled by the node operator.

Tests: `npm run typecheck && npm test` (fake node at the HTTP edge).
