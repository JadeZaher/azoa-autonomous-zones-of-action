---
type: doc
scope: devkit/mcp-server
---

# devkit/mcp-server - tests and rationale for the plugin's local server

The shipped code is `devkit/plugin/server/` (plain ESM, Node >= 20, **zero runtime dependencies**). This folder holds its tests and these notes. Run: `npm ci && npm test` (about two seconds; spawns the real server a few times).

## What holds, and what does not

Holds:
- The key never appears in a tool result, a tool error or CLI output. One scrubber sits on every outgoing line (section scrubbing).
- The key is sent only to an allowlisted origin: the standard AZOA address, loopback, or the origin the launching environment named in `AZOA_API_URL` (section origin).
- The server asks the member directly before a run or a publish when the client supports elicitation (section consent).

Does not hold:
- **The key sits in a plain file in the member's profile.** An agent with file or shell access to that folder can read it, and no code in this package can prevent that. Mitigate it in the harness (below).
- Where the client cannot elicit, the member's "yes" is the assistant's `agreed: true`; a misled assistant can set it. The tool result says so.
- Text from the AZOA server is untrusted. It is fenced under `untrusted_server_text` and each tool description says so, but a model can still be steered by it.

Blast radius if the key is taken: it expires in 14 days, works on a test network only, carries only the authoring scopes (`dapp:develop`, `action:execute`) and can be revoked on the API keys page.

### Recommended harness deny rule

Config directory: `%APPDATA%\azoa-devkit` on Windows (normally `C:\Users\<you>\AppData\Roaming\azoa-devkit`); `$XDG_CONFIG_HOME/azoa-devkit` or `~/.config/azoa-devkit` on macOS and Linux. In Claude Code settings:

```json
{ "permissions": { "deny": ["Read(~/.config/azoa-devkit/**)", "Edit(~/.config/azoa-devkit/**)"] } }
```

On Windows use `Read(~/AppData/Roaming/azoa-devkit/**)` and `Edit(~/AppData/Roaming/azoa-devkit/**)`. This blocks the harness's file tools. It does not stop a shell command such as `cat` unless the shell is sandboxed or denied too.

## Why the code lives in `plugin/server/`

`/plugin install` copies only `devkit/plugin/` to the user's machine and runs no build or `npm install`. Anything the server needs must sit inside that folder and run as written. So: no bundler (nothing to go stale, so no extra drift check) and no dependencies. `plugin/server/data/{rules,templates}.json` are copies written by `scripts/build-devkit.mjs`; the existing `devkit` CI job's `git diff --exit-code` already covers them.

## protocol

`lib/mcp.mjs` speaks MCP stdio directly: newline-delimited JSON-RPC (spec `basic/transports`, stdio), `initialize` (echoes a supported `protocolVersion`, records client capabilities), `ping`, `tools/list`, `tools/call`, and one server-to-client request, `elicitation/create`. The official SDK is a devDependency only: `test/stdio.test.mjs` drives the real process with the SDK's `Client`, with and without the elicitation capability. Logging goes to stderr only; stdout is the protocol channel. A line that is not a JSON object gets a JSON-RPC error; `index.mjs` also logs, rather than dies on, a stray exception.

## key-store

OS keychains need a native module (or a platform CLI) on every OS, which the no-build plugin cannot ship. The key is `session.json` in the config dir (`AZOA_DEVKIT_HOME` overrides), written to a randomly named temp file with exclusive create (`wx`) and mode 0600, then renamed; the directory is 0700. On POSIX a looser `session.json` is tightened to 0600 on load with one stderr warning. **On Windows the mode bits do nothing: the file inherits the user-profile ACL.** `state.json` beside it holds preview records and idempotency keys (no secrets); its read-modify-write goes through a per-process promise queue (`updateState`) and the same atomic write.

## scrubbing

One exit point. `lib/mcp.mjs` serialises every outgoing JSON-RPC message and runs the whole line through `scrub()` (`lib/scrub.mjs`): `azoa_[0-9a-f]{64}` plus every exact secret registered in the process (the stored key when loaded, the pairing verifier when generated). The CLI has one writer (`lib/cli.mjs`) that scrubs and also strips C0/C1 control characters and ESC, so server text cannot steer the terminal. Requests never log headers.

## origin

The stored `apiUrl` is never trusted as-is. On every call `signedCall` normalises it and accepts it only if it equals `DEFAULT_API_URL`, is loopback, or equals the server process's own `AZOA_API_URL` (set by the harness at launch; a tool call cannot change it). Otherwise nothing is sent: "Stored sign-in points at an unexpected address. Run /azoa:login again." If `AZOA_API_URL` names a different origin than the key's, the call is also refused. `rawCall` uses `redirect: 'manual'` and caps bodies at 1 MB (the transfer is aborted). API URLs must be https, except `localhost`, `127.0.0.1` and `[::1]`.

CLI: there is no `--api-url` flag; the origin is `AZOA_API_URL` or the default. Signing in to an origin that is neither default nor loopback, or replacing a sign-in to a different origin, needs a TTY confirmation (refused without one). The approval page address returned by the server must match the expected page origin (`PAGE_ORIGINS` in `lib/config.mjs`: default API -> `https://azoa.ardanova.com`; loopback API -> any loopback; custom API -> printed with a "check this address" line). The user code must match `^[A-Z0-9-]{4,12}$` and the key `^azoa_[0-9a-f]{64}$` before anything is stored. The poll interval is clamped to 1-30 s and the total wait to 15 minutes.

Default API origin: `https://azoa-api-production.up.railway.app`; change `DEFAULT_API_URL` and `PAGE_ORIGINS` together if the canonical origin differs.

## client-name

The name the member sees on the approval card (and in the key name `AZOA DevKit (<name>)`, visible on the API keys page) is chosen by the tool and never verified: the page says so, and the typed code is the real binding. Default is the generic `Coding tool`. To tell two machines apart set `AZOA_DEVKIT_CLIENT_NAME` (your own label) or `AZOA_DEVKIT_INCLUDE_HOSTNAME=1`, which sends `Coding tool on <host name>`: the host name then leaves your machine, is stored with the pairing and shown in the key list, and host names often contain real names. The server keeps 40 ASCII characters (letters, digits, space, hyphen, underscore); anything longer becomes `Unnamed tool`, so the CLI trims first.

## consent

`run_workflow` and `publish_workflow` share `confirmWithMember` (`lib/tools.mjs`). If the client declared the `elicitation` capability (empty object or `form`; spec 2025-11-25, client/elicitation), the server sends `elicitation/create` with a message marked as coming from the tool, not the assistant, naming the workflow, and proceeds only on `action: "accept"` with `confirm: true`. Decline, cancel, error or a 120 s timeout all mean "not confirmed", and the model-set `agreed` is ignored. If the client did not declare it, `agreed: true` is required and the result carries a note that the confirmation came from the assistant. `acknowledgeEconomicEffects` is `true` only after one of those paths.

`run_workflow` also needs a `previewHash` recorded by `preview_workflow` of the same workflow within 10 minutes; a successful start consumes the preview. The idempotency key is persisted per `actionId:previewHash` before the request, so a lost response is retried with the same key without asking the member again; a caller-supplied key is accepted only if it matches the recorded one, otherwise a new preview is needed.

## Login

`login` runs the device pairing in the CLI process only (`lib/pairing.mjs`): the verifier is generated, held in memory and registered with the scrubber; the key goes straight to the store. There is deliberately **no `login` MCP tool**: the design fixes nine tools. `/azoa:login` has the agent run the CLI in the background (output is a link and a code, both meant for the human); `login --paste` refuses without a TTY and is never run by an agent.

## Tool surface notes

- Every tool answers `Not signed in. Run /azoa:login.` when the store has no key.
- Server-written text (results, messages, rule matches) sits under `untrusted_server_text`; each tool result is capped at 20 KB with a truncation note.
- `validate_workflow` takes `body` (create payload; saves a new draft each call, since the update route cannot replace nodes) or `actionId`. Server messages are split on `; ` and matched against each rule's `pattern`.

## Deferred

- Keychain storage (revisit if a no-build option appears).
- `continue_run` / `send_signal` carry no idempotency key: `ActionController.Advance` and `Signal` never read one and the manager ignores it, so sending one would be theatre. Revisit if the server adds it.
- `list_templates` reads the committed export, not `GET api/Action/templates`.
- `${CLAUDE_PLUGIN_ROOT}` substitution in command text is unverified against a live Claude Code install.
- The accept path of the CLI's TTY confirmation is not tested (needs a pseudo-terminal); the refusal path is.
