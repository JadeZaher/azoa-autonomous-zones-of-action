---
type: doc
scope: Mcp
---

# Mcp — the public AZOA MCP connector

`/mcp` is a public, OAuth-protected MCP server (ModelContextProtocol.AspNetCore 1.3.0, Streamable HTTP) that any AZOA member can
add to an MCP client by URL. The OAuth side (tokens, grants, client metadata) lives in `Services/McpConnector/AGENTS.md`. Public
docs: `docs/connector/README.md` and `docs/connector/security.md`.

The seven internal tools that used to sit at `/mcp` (action_reachability, action_catalog, action_author, holon_traverse,
nft_ownership_graph, user_scoped_query, vector_search) and their `McpAuthMiddleware`/bridge/registry were deleted: nothing in the
repo called them, and a generic table reader has no place on a public endpoint.

## §auth

`McpServerSetup.MapMcpConnector` maps `McpConnector:ResourceUrl`'s path only when `McpConnector:Enabled`. The endpoint requires
policy `McpConnector`, whose only scheme is `McpAccess` (`McpAccessAuthenticationHandler`): a Bearer token that
`IMcpTokenService.ValidateAccessAsync` accepts — ES256 from the OIDC signing keys, `typ=at+jwt`, `aud` = the resource URL,
`token_use=mcp_access`, a live grant (`fid`) for the same member and client, an active non-shell member whose sign-out-everywhere
watermark postdates nothing. Login JWTs (HS256), API keys (no Bearer) and `oidc_*` tokens (wrong audience and kind) all fail.
The endpoint carries `CredentialFreePublicEndpointAttribute` so the default multi-scheme never runs the JWT or API-key handler
there. A 401 carries `WWW-Authenticate: Bearer resource_metadata="<origin>/.well-known/oauth-protected-resource", scope="mcp:read"`.
The reverse rule is in `Program.cs` `OnTokenValidated`: an `mcp_access` principal is failed on every API route, beside the OIDC rule.

## §tools

`Tools/AzoaConnectorTools.cs`, eleven tools with DevKit parity (`devkit/plugin/server/lib/tools.mjs`) plus read-only discovery & channel status (`list_my_workflows`, `list_my_runs`, `get_notification_channels`), each calling stores/managers
in-process as the member (`McpCaller.From(context.User)`); no token is forwarded anywhere.

| Tool | Scope | Hint | Calls |
| --- | --- | --- | --- |
| whoami | mcp:read | read-only | user store, grant, posture |
| list_templates | mcp:read | read-only | embedded `templates.json` |
| validate_workflow | mcp:read | read-only | `IActionManager.CheckPublishGraph[Async]` (publish stack, persists nothing) |
| preview_workflow | mcp:read | read-only | `PreviewRunAsync` |
| read_run | mcp:read | read-only | `GetRunAsync` + `GetExecutionStateAsync` (public projection) |
| publish_workflow | dapp:develop + live developer role | destructive | `CreateAsync` (body) then `PublishAsync` |
| run_workflow | action:execute + test posture | destructive | hash check; another publisher's workflow needs the member's confirmation; member-class steps park (Services/McpConnector/AGENTS.md §run-policy) |
| send_signal | action:execute + test posture | destructive | `SignalAsync`, runs the member started only |

Differences from the local DevKit server, each deliberate: `validate_workflow` never saves a draft (so it is truly read-only;
`publish_workflow` takes `body` instead); `run_workflow` binds to the current `publishedVersionHash` instead of a local preview
ledger (the server is stateless) and returns the idempotency key it used; `send_signal` is confirmed like the other writes;
`continue_run` is not offered in Phase 1.

Writes confirm through `ConfirmAsync`: elicitation when the client declared it (the `agreed` flag is then ignored), otherwise
`agreed: true` and the result says the assistant confirmed. The stateless transport (default) cannot elicit (SDK: server-to-client
requests need a session), so in production today every write takes the `agreed` path; `McpConnector:Stateless=false` turns
elicitation on but needs session affinity. Each write call appends one `mcp_tool_audit` row (member, client id, grant, tool,
target, outcome ok|refused|failed, who confirmed); tokens are never written.

Server-stored text (names, run payloads, validator messages) is returned under `untrusted_server_text`, as in the DevKit.

## §skills

`AZOA.WebAPI.csproj` embeds `devkit/plugin/skills/**/*.md`, `devkit/plugin/prompts/*.md` and
`devkit/plugin/server/data/templates.json` at build; `McpSkillLibrary` serves them: each skill as resource
`azoa://skills/<name>` (references as `azoa://skills/<name>/references/<file>`), each prompt as an MCP prompt named after its file
(`07-test-run.md` -> `test-run`), and the server `instructions` built from the azoa-orient skill's opening, limits and test-network
sections. One source of truth: edit devkit/plugin, rebuild. Operator material (`docs/node-operations`,
`.claude/skills/azoa-node-operator`) is never embedded.

## §limits

Rate-limit policy `mcp-connector`: `McpConnector:RequestsPerMinute` per bearer token (SHA-256 of the header, never the raw value),
else per address. The global limiter still applies.
