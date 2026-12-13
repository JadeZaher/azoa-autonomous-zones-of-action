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
- **TOTP windows**: a code is single-use per 30 s window. `nextTotpCode` never reuses a window this process already used and avoids the last 2 s of a window; a rejected code (spent elsewhere, e.g. by the CLI) is retried once in the next window. After two failures login is suspended for 5 minutes so a wrong seed cannot trip the node's five-strikes lockout. ANY login failure starts a cooldown (5 min for auth failures, 1 min otherwise) that replays the same error without touching the node, and at most 4 login attempts start per minute (`MAX_LOGINS_PER_MINUTE`). An unparseable session expiry counts as already expired. The clock and sleep are injectable (`Clock`) so tests use virtual time.

## §manifest (`../node-admin-tools/`)

Tool name, description, input schema, permission and class are NOT in `src/tools.ts`: they come from `tools/node-admin-tools/manifest.json` (see its `AGENTS.md`), and `tools.ts` only holds handlers. `tools.ts` throws at load when handlers and manifest disagree. After the C# route map changes run `npm run generate:allowlist` then `npm run sync:manifest`; `test/manifest.test.ts` fails on drift and enforces the permission/class architecture rules.

## §allow-list (`src/allowlist.ts`, `scripts/`)

`scripts/route-map.mjs` parses the C# map; `generate-route-allowlist.mjs` writes `src/route-allowlist.json` (committed). `test/routeAllowlistDrift.test.ts` re-parses the C# on every run and fails when the JSON differs, so a new route, a changed permission or a changed Recent flag forces a regenerate. Only GET entries are reachable. Path matching refuses encoding, dot segments, empty segments, queries in the path and trailing slashes; `{placeholder}` segments match one id-shaped segment. The `money_read` and `money_recover` tables (`src/moneyRoutes.ts`) are also checked against the map by tests.

## §writes

Every write tool requires `reason`, is logged to the JSONL activity log on every path (ok, node error, refused locally), and sets `needsRecent`. Consequential writes (`money_recover`, wallet archive/transfer, invitation revoke, and `invitation_create` for node-admin or verified) refuse without `confirm === true` before any HTTP call (`requireConfirm`). node-admin invitations are off unless `AZOA_NODE_MCP_ALLOW_ADMIN_INVITES=1`; role names are trimmed, lowercased and checked against the built-in list (never node-owner). Write tools return picked fields, not whole node bodies. Ids and allow-list placeholders share one character class (`SEGMENT_CHARACTERS`) and ids are sent unencoded, so whatever passes validation is exactly what the matcher accepts. `invitation_create` returns the one-time `inviteUrl` to the caller; the log records only the invitation id and kind.

## §secrets

`src/scrub.ts` is a defence-in-depth redaction point for protocol output and log lines, NOT the primary control: the primary control is that no code path emits secrets. It holds the session token, the key material (base64, base64url and hex of the DER and of the raw seed), the TOTP seed and the passphrase. TOTP codes are never registered: they expire in 30 s, never appear in responses, and would blank unrelated 6-digit numbers. Tests assert on real output that the registered secrets do not appear and that a number equal to a used code survives. `credentialFiles.ts` refuses symlinked key/TOTP files and warns once when they are readable by others (mode bits on POSIX, `icacls` on Windows).

## �genesis

`platform_genesis_authorize_accept` mirrors `POST .../creation/{id}/authorize-and-accept` (GL-19): the node verifies caps and payer before persisting anything, so a refusal leaves the operation untouched. `platform_genesis_continue` is the only tool that can broadcast and is gated by `confirmIrreversible: true`, not `confirm`, so a generic "confirm" habit cannot trip it. Both need `platform.genesis` (Recent), already in the route map.

## Deferred

No timeout on node HTTP calls (the CLI's client has none; add an AbortSignal there if a hung node becomes a problem). `payout-resolve`, `fiat-reversal-*` and the other recovery routes are not offered; add them to `moneyRoutes.ts` (the drift test will check them). Single factor on this account: see README.

`test/routeAllowlistDrift.test.ts` is committed (the root `.gitignore` re-includes this package's tests); it was missing from #61, so drift went unchecked. The legacy operator-only `/mcp` routes are grant rows with no permission, and `allowlist.ts` refuses the `mcp` path outright.
