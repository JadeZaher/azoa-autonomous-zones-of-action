---
type: doc
scope: devkit/mcp-server
---

# devkit/mcp-server - tests and rationale for the plugin's local server

The shipped code is `devkit/plugin/server/` (plain ESM, Node >= 20, **zero runtime dependencies**). This folder holds its tests and these notes. Run: `npm ci && npm test` (about one second; spawns the real server once).

## Why the code lives in `plugin/server/`

`/plugin install` copies only `devkit/plugin/` to the user's machine and runs no build or `npm install`. Anything the server needs must sit inside that folder and run as written. So: no bundler (nothing to go stale, so no extra drift check) and no dependencies. `plugin/server/data/{rules,templates}.json` are copies written by `scripts/build-devkit.mjs`; the existing `devkit` CI job's `git diff --exit-code` already covers them.

## protocol

`lib/mcp.mjs` speaks MCP stdio directly: newline-delimited JSON-RPC (spec `basic/transports`, stdio), `initialize` (echoes a supported `protocolVersion`), `ping`, `tools/list`, `tools/call`. It needs no more than that, which is why the official SDK is a devDependency only: `test/stdio.test.mjs` drives the real process with the SDK's `Client` so protocol drift shows up as a red test. Logging goes to stderr only; stdout is the protocol channel.

## key-store

OS keychains need a native module (or a platform CLI) on every OS, which the no-build plugin cannot ship. The key is a JSON file `session.json` in the user config dir (`%APPDATA%\azoa-devkit` on Windows, `$XDG_CONFIG_HOME/azoa-devkit` or `~/.config/azoa-devkit` elsewhere; `AZOA_DEVKIT_HOME` overrides), written to a temp file with mode 0600 and renamed into place; the directory is 0700. **On Windows the mode bits do nothing: the file inherits the user-profile ACL**, which already limits it to the user, SYSTEM and administrators. `state.json` beside it holds preview hashes and idempotency keys (no secrets, same mode).

## scrubbing

One exit point. `lib/mcp.mjs` serialises every outgoing JSON-RPC message and runs the whole line through `scrub()` (`lib/scrub.mjs`): `azoa_[0-9a-f]{64}` plus every exact secret registered in the process (the stored key when loaded, the pairing verifier when generated). The CLI scrubs every line it writes. Requests never log headers. A tool handler therefore cannot leak by forgetting; only a new output path that bypasses `serve()` or `runCli()` could.

## origin binding

`session.json` stores the API origin the key was issued by. `signedCall` refuses when `AZOA_API_URL` names a different origin, and `rawCall` uses `redirect: 'manual'` so a 3xx cannot carry `X-Api-Key` elsewhere. API URLs must be https, except `localhost`, `127.0.0.1` and `[::1]`; only the origin is kept. Default origin: `https://azoa-api-production.up.railway.app` (the live node named in the track notes; no `devkit/` doc named one before this slice). Change `DEFAULT_API_URL` in `lib/config.mjs` if the canonical origin differs.

## consent and idempotency (`run_workflow`)

The member's yes is a tool input, never a default: `agreed` must be `true`. `previewHash` must equal the hash recorded by a prior `preview_workflow` of the same workflow (kept in `state.json`), and is sent as `expectedPublishedHash`, which the server also checks. The idempotency key is persisted per `actionId:previewHash` **before** the request, so a lost response is retried with the same key and cannot start a second run; a caller wanting another run passes a new `idempotencyKey`.

## Login

`login` runs the device pairing in the CLI process only (`lib/pairing.mjs`): the verifier is generated, held in memory and registered with the scrubber; the key goes straight to the store. There is deliberately **no `login` MCP tool**: the design fixes nine tools, and a tool would have to hold a long poll inside the MCP process for no gain over the CLI. `/azoa:login` has the agent run the CLI in the background (output is a link and a code, both meant for the human); `login --paste` refuses without a TTY and is never run by an agent.

## Tool surface notes

- Every tool answers `Not signed in. Run /azoa:login.` when the store has no key (including `list_templates`, so the answer is uniform).
- `validate_workflow` takes `body` (create payload; saves a new draft each call, since the update route cannot replace nodes) or `actionId`. Server messages are split on `; ` and matched against each rule's `pattern`; unmatched text comes back as the server's own message.
- Server envelope: `{ isError, message, result, code }`; `signedCall` returns `result`.

## Deferred

- Keychain storage (revisit if a no-build option appears, or the plugin gains a build step).
- `continue_run` / `send_signal` do not send an `Idempotency-Key`; the SDK allows one. Add when a retry duplicate is observed.
- `list_templates` reads the committed export, not `GET api/Action/templates` (the design left open which is authoritative).
- The `/azoa:login` flow relies on `${CLAUDE_PLUGIN_ROOT}` being substituted in command text; unverified against a live Claude Code install. The MCP side (`.mcp.json`) uses the documented form.
