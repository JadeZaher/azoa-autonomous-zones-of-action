---
type: directory-doc
---

# tools/azoa-node-mcp: design notes

An MCP stdio server that operates an AZOA node as one named node-admin account. Protocol plumbing mirrors `devkit/plugin/server/lib/mcp.mjs` (newline-delimited JSON-RPC, tools only, one scrub point). It is TypeScript, bundled by tsup, because it imports the CLI's crypto and HTTP modules from `../azoa-node-cli/src` instead of shelling out; `dist/index.js` has no runtime dependencies.

## §session (`src/session.ts`)

- **Lazy login**: nothing happens until the first tool call. Login mirrors `azoa-node-cli/src/commands/login.ts`: challenge, audience must equal the pinned `AZOA_NODE_URL` origin, sign the canonical message with the key, post with a TOTP code.
- **Serialised logins**: `loginShared()` hands every concurrent caller one in-flight promise, so parallel tool calls never race challenges or burn two TOTP windows.
- **Recency guard**: the node demands a login from the last 10 minutes for writes. `needsLogin(needsRecent)` re-logs in when the session is older than 8 minutes before a write (and before GETs the route map marks "Recent"). Reads only re-login on expiry.
- **One retry, never a loop**: a 401 or a step-up 403 triggers one re-login and one repeat of the request; a second rejection is returned as an error. `reloginAfterRejection` skips the login when another caller already replaced the rejected token.
- **TOTP windows**: a code is single-use per 30 s window. `nextTotpCode` never reuses a window this process already used and avoids the last 2 s of a window; a rejected code (spent elsewhere, e.g. by the CLI) is retried once in the next window. After two failures login is suspended for 5 minutes so a wrong seed cannot trip the node's five-strikes lockout. The clock and sleep are injectable (`Clock`) so tests use virtual time.

## §allow-list (`src/allowlist.ts`, `scripts/`)

`scripts/route-map.mjs` parses the C# map; `generate-route-allowlist.mjs` writes `src/route-allowlist.json` (committed). `test/routeAllowlistDrift.test.ts` re-parses the C# on every run and fails when the JSON differs, so a new route, a changed permission or a changed Recent flag forces a regenerate. Only GET entries are reachable. Path matching refuses encoding, dot segments, empty segments, queries in the path and trailing slashes; `{placeholder}` segments match one id-shaped segment. The `money_read` and `money_recover` tables (`src/moneyRoutes.ts`) are also checked against the map by tests.

## §writes

Every write tool requires `reason`, is logged to the JSONL activity log on every path (ok, node error, refused locally), and sets `needsRecent`. `money_recover` additionally refuses without `confirm === true` before any HTTP call. `invitation_create` returns the one-time `inviteUrl` to the caller; the log records only the invitation id and kind.

## §secrets

`src/scrub.ts` is the single redaction point for protocol output and log lines. `config.ts` registers the key file's private-key field, the TOTP seed and passphrase; `session.ts` registers each code and token as it is created. The tests assert, on real output, that none of them appear.

## Deferred

No timeout on node HTTP calls (the CLI's client has none; add an AbortSignal there if a hung node becomes a problem). `payout-resolve`, `fiat-reversal-*` and the other recovery routes are not offered; add them to `moneyRoutes.ts` (the drift test will check them). Single factor on this account: see README.
