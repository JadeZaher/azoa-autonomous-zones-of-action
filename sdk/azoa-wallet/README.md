# @azoa/sdk

Cross-platform TypeScript SDK for AZOA — a typed HTTP client + fluent facades
over the AZOA WebAPI, built for **browser / React Native / Lynx**. Client-side
signing, multi-chain wallet, durable node-side DEX swaps, and a durable **workflow** run
driver. No `btoa`/`atob`/`Buffer`; pure-JS encoding only.

```ts
import { AzoaClient } from "@azoa/sdk";

const azoa = new AzoaClient({
  apiUrl: "https://api.azoa.example",
  apiKey: "azoa_pk_…", // server-to-server (tenant) auth
});
```

All public methods return a `Result<T, SdkError>` discriminated union and never
throw — except the synchronous input-guard throw (`assertUuid` / non-empty
string) that fires before any network call. Check the result with `isOk` /
`isErr`:

```ts
import { isOk } from "@azoa/sdk";

const res = await azoa.workflow.templates /* … */;
if (isOk(res)) { /* res.value */ } else { /* res.error: SdkError */ }
```

Bridge base-unit amounts are decimal strings in both request and response
contracts. This preserves every value through `ulong.MaxValue` without crossing
JavaScript's unsafe-number boundary. Tenant custody capabilities and KYC session
responses also expose `developmentSimulation`; integrations should display that
state and must not present simulated verification as production KYC.

---

## Sign in with AZOA (`azoa-sdk/auth`, `/auth/react`, `/auth/node`)

OIDC relying-party kit for the AZOA provider: authorization code + PKCE (S256), ES256 ID tokens, WebCrypto only (no new dependency).

```ts
import { createAzoaOidcClient } from "azoa-sdk/auth";
const client = createAzoaOidcClient({ issuer, clientId, redirectUri });
location.assign(await client.startSignIn());          // the host navigates
const { claims, accessToken } = await client.handleCallback(location.href); // on the redirect URI
```

- **Identity key is `claims.iss` + `claims.sub`.** `sub` is pairwise per site. **Never link or merge accounts by `email`.** It appears only when AZOA has proven the mailbox, and a verified email is not an identity.
- `claims.azoa_id` (cross-site AZOA id) is present only with scope `azoa` and either a first-party client or the person's per-site consent. Absence is normal, never an error.
- Each callback `state` is accepted once; `nonce`, `at_hash`, `iss`, `aud`, `azp`, `exp` are checked; only `ES256` is accepted, and the JWKS is refetched once for an unknown `kid`.
- Elements: `defineAzoaElements()` registers `<azoa-sign-in issuer client-id redirect-uri prompt label auto-redirect>` (fires cancelable `azoa-redirect {url}`) and `<azoa-approve request-id status-url poll-interval>` (polls your backend's status route; fires `azoa-approval-decided`). Neither contains an input; they never collect credentials.
- React (`azoa-sdk/auth/react`): `<AzoaAuthProvider client>`, `useAzoaAuth()`, `<SignInButton>`, `<ApproveRequest>`; `slots` and `messages` override the markup and copy, `onRedirect` receives URLs.
- Node (`azoa-sdk/auth/node`): `verifyAzoaToken(token, { issuer, audience })` (audience is `{issuer}/connect/userinfo`), `azoaAuthMiddleware(options)` (Express/Connect shaped; sets `req.azoa`), `verifyAzoaWebhook(jwt, { issuer, audience: clientId })` for step-up webhooks.

---

## Money UI (`azoa-sdk/money`, `azoa-sdk/react`)

Host apps render AZOA's add-funds, cash-out, KYC and consent UI without holding a credential in the
browser: the host implements `AzoaMoneyTransport` over its own backend (the only holder of the tenant API
key) and injects it. Components are unstyled (`slots`, `className`) and never navigate on their own.

```tsx
import { AzoaMoneyProvider, MoneyGate, AddFundsForm } from "azoa-sdk/react";

<AzoaMoneyProvider
  transport={transport}
  subject={session.userId}
  // Stripe Checkout, Stripe Connect and the Identomat widget are admitted by default; list any other page you use.
  allowedRedirectOrigins={["https://app.example.com"]}
  onRedirect={url => router.push(url)}
>
  <MoneyGate require="ready">
    <AddFundsForm currencyCode="usd" presets={[10_00, 25_00]} returnedIntentId={searchParams.get("intent")} />
  </MoneyGate>
</AzoaMoneyProvider>
```

A host transport must implement authoritative void-or-reveal for each supported flow:

| Method                               | Successful value                                                       |
| ------------------------------------ | ---------------------------------------------------------------------- |
| `checkout.void(requestKey)`          | `{ outcome: "voided", intentId }` or `{ outcome: "revealed", intent }` |
| `cashOut.void(requestKey)`           | `{ outcome: "voided" }` or `{ outcome: "revealed", cashOut }`          |
| `sale.void({ requestKey, quoteId })` | `{ outcome: "voided" }` or `{ outcome: "revealed", sale }`             |

`sale` is optional; its `void` method is required when sale support is provided. Forward these calls to
your backend's atomic admission fence. `voided` proves that the saved key cannot admit a later payment;
`revealed` supplies the existing named record for reconciliation. It does not cancel that record.
The SDK's discard actions use these responses; a failed or malformed void never clears the key.

Keep the exact saved request and key after a lost reply, timeout, ambiguous successful response, or later
permission/setup refusal. Resume with the same key or use the authoritative void action before starting
another request. A refusal status alone does not prove that an earlier attempt moved no money.

Use durable, subject-scoped storage. Admission reads fail closed on unreadable or corrupt saved data.
When migrating old storage, preserve the original request bytes and any named-record or review evidence;
conflicting keys, amounts, or evidence must block a replacement request. Do not fall back to an empty
in-memory store. Bind host callbacks to the active session and check the expected subject again in your
backend before every write, including callbacks delayed by a cross-tab lock.

Sale quotes, sale records, balances and saved sale requests may carry explicit `currencyDecimals` for a
custom denomination. Supply its authoritative symbol and precision consistently; ISO currencies retain
their normal default. Money views use safe integer minor units and precision from 0 through 18. Reject
out-of-range amounts before conversion, and never substitute a display-only reference price for proceeds.

The node's cash-out void endpoint is disabled by default (`Fiat:OffRamp:RequestVoidEnabled=false`). An
operator must confirm that old unfenced processes have drained before enabling it. Until then, a void
refusal keeps the request saved; hosts must retain reconciliation and retry controls.

Verify a transport with `runMoneyTransportContract` from `azoa-sdk/money/testing`. Design notes:
`src/money/AGENTS.md`, `src/react/AGENTS.md`.

---

## Workflow SDK (`azoa.workflow`)

DESIGN a workflow *shape* once as an `ActionTemplate` (a DAG of generic nodes with
`{{param}}` slots), then DRIVE many actors through **durable, step-addressable**
runs of that shape. The economic / token domain stays in the consumer app; this
SDK exposes **mechanism-only** primitives — no economic semantics.

### Template authoring (DESIGN once)

```ts
// Create a reusable shape
const created = await azoa.workflow.createTemplate({
  name: "onboarding",
  nodes: [/* … */],
  edges: [/* … */],
  parameters: JSON.stringify({ amount: "1000" }),
});

// Read templates
const tpl  = await azoa.workflow.getTemplate(templateId);
const all  = await azoa.workflow.listTemplates();

// Instantiate an action from a template with {{param}} values
const action = await azoa.workflow.instantiate(templateId, { amount: "1000" });
```

### The fluent `action()` run driver (DRIVE)

`azoa.workflow.action(...)` opens a **run handle** whose chainable methods map
1:1 onto the durable-workflow-engine advancement endpoints. The handle is
**awaitable (thenable)**: the chain runs in order and resolves to the final
`Result<WorkflowRunResult, SdkError>`. The first error **short-circuits** the
rest of the chain (no throw).

```ts
// Phase-by-phase drive — action(step1).step(step2B)
const result = await azoa.workflow
  .action(actionId)
  .start({ params: { amount: "1000" } })
  .step("11111111-1111-1111-1111-111111111111")   // POST runs/{runId}/advance {fromNodeId}
  .step("22222222-2222-2222-2222-222222222222");

if (isOk(result)) {
  console.log(result.value.status); // e.g. "Running" | "Suspended" | "Succeeded"
}
```

Three explicit entrypoints disambiguate what you're driving (no id-shape
sniffing):

```ts
azoa.workflow.action(actionId);                 // existing action → start-workflow
azoa.workflow.action.fromTemplate(templateId); // instantiate, then start-workflow
azoa.workflow.action.run(runId);               // re-attach to a prior run
```

### Hybrid: start-and-signal-at-gates

A run can be driven **phase-by-phase** (`.step()`) OR
**start-and-signal-at-gates** (`.start()` then `.signal()`); both compose on the
same handle.

```ts
const handle = azoa.workflow.action(actionId);
await handle.start({ params });
// … run auto-advances and parks at a gate …
await handle.signal("gate-phase-1", "phase-met"); // POST runs/{runId}/signal {gateId, payload}
```

> **`gateId` is a free string**, not a UUID — it is guarded as a non-empty
> string. `payload` is a string (or `null`).

### Suspend awareness + status

```ts
azoa.workflow
  .action(actionId)
  .onSuspend((run) => {
    // fires when a call leaves the run Suspended / AwaitingSignal / AwaitingTimer
    console.log("parked:", run.status, "run", run.id);
  })
  .start({ params });

// Explicit poll for long-parked runs (GET /api/action/runs/{runId})
const status = await azoa.workflow.action.run(runId).status();
```

`WorkflowRunStatus` mirrors the engine 1:1: `Pending`, `Running`, `Succeeded`,
`Failed`, `Forked`, `Cancelled`, `Suspended`, `AwaitingSignal`, `AwaitingTimer`.
Helpers `isAwaiting(status)` / `isTerminal(status)` are exported.

### Idempotency on value-moving advances

`.step()` and `.signal()` take an optional `{ idempotencyKey }` that sets the
`Idempotency-Key` header (same plumbing as `executeSwap`). When absent the server
falls back to its deterministic content key.

```ts
await azoa.workflow
  .action(actionId)
  .start({ params })
  .step(nodeId, { idempotencyKey: crypto.randomUUID() });
```

### Acting FOR a child user — `forActor`

A tenant principal (authed by `X-Api-Key`) can drive a run **as** one of its
child users. `forActor` takes a plain user id; on the first advancement call
the SDK lazily acquires a short-lived child credential
(`POST /api/tenant/users/{childUserId}/credential`, with the tenant
`X-Api-Key` as the principal), caches the child JWT for the handle's lifetime,
re-acquires it on expiry, and threads it as a per-run `Authorization: Bearer`
override on the advance/signal calls — leaving the global tenant `X-Api-Key`
untouched.

```ts
await azoa.workflow
  .action.fromTemplate(templateId)
  .forActor(childUserId)        // or .start({ actor: childUserId })
  .start({ params: { amount: "1000" } })
  .step(nodeId);
```

When no `forActor` (or `actor`) is set, the run uses the active session token /
API key unchanged.

### Typed `nodeConfig` builders

Pure helpers that serialize the **generic mechanism** params of each node type
into the `Config` JSON string a template/action node carries. They type only
generic params — amounts are **strings**, and there is no rate, token meaning, or
economic concept. A raw `Config` is always accepted as an escape hatch.

```ts
import { nodeConfig } from "@azoa/sdk";

nodeConfig.gateCheck({ predicate: "upstream.swap.outAmount >= reads.threshold",
                       reads: { threshold: "1000" } });
nodeConfig.emit({ payload: { event: "granted" } });
nodeConfig.swap({ request: { chain: "algorand", quoteId, walletAddress } });
nodeConfig.grant({ request: { walletId, name: "Reward", chainId: "algorand" },
                   holonId });
nodeConfig.transfer({ nftId, request: { targetUserId, walletId } });
nodeConfig.refund({ nftId, request: { targetUserId, walletId } });

// Escape hatch for un-typed node kinds:
nodeConfig.raw({ anything: "goes", amount: "100" });
```

### Worked illustration (non-normative)

A reward flow might compose `swap → gateCheck → grant`: swap inputs at the DEX
rate, gate on a phase predicate over the swap's output, then grant an asset to
the actor. The economic meaning of those amounts lives in the **consumer app** —
this SDK only wires the generic mechanism.

---

## Path constants

The workflow run-driver routes are exported on `API_PATHS` (from
`@azoa/sdk/api`):

| Constant | Route |
| --- | --- |
| `ACTION_START_WORKFLOW(actionId)` | `POST /api/action/{actionId}/start-workflow` |
| `ACTION_RUN_ADVANCE(runId)` | `POST /api/action/runs/{runId}/advance` |
| `ACTION_RUN_SIGNAL(runId)` | `POST /api/action/runs/{runId}/signal` |
| `ACTION_RUN_STATUS(runId)` | `GET /api/action/runs/{runId}` |
| `ACTION_RUN_EXECUTION_STATE(runId)` | `GET /api/action/runs/{runId}/execution-state` |
| `TENANT_CHILD_CREDENTIAL(userId)` | `POST /api/tenant/users/{userId}/credential` |
