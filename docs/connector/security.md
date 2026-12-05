---
type: doc
scope: docs/connector
---

# AZOA MCP connector — security model

How the connector keeps a member's access narrow. Implementation notes: `Mcp/AGENTS.md`, `Services/McpConnector/AGENTS.md`.

## Token kinds and audiences

| Token | Signed | Audience | Accepted by |
| --- | --- | --- | --- |
| Login session (`token_use=login`) | HS256, node secret | the node API | the AZOA API; refused at `/mcp` |
| Relying-party OIDC (`oidc_access`, `oidc_id`) | ES256, node signing keys | userinfo / the client | userinfo only; refused at `/mcp` and on the API |
| Connector (`mcp_access`) | ES256, node signing keys | the MCP URL | `/mcp` only; refused on every API route |

`/mcp` has its own authentication scheme that accepts only `mcp_access` with the MCP URL as audience, a live grant, an active member
and a grant made after the member's last "sign out everywhere". API keys are not accepted there. The API's bearer validation refuses
`mcp_access` explicitly. Tool calls run inside the node as the member; a token is never forwarded to another service.

An access token is issued only when the authorize and token requests name the MCP URL as `resource` (RFC 8707); a code issued
without it, or a relying-party code, never yields one.

## Refresh rotation

A refresh token is issued only with `offline_access`, is stored only as a digest, and works once. Each use returns a new one.
Presenting a used token is treated as theft: the whole connection (grant) is revoked, including the current access token. Refresh
tokens are bound to the client that received them. A connection ends after 7 idle days or 30 days in total, when the member
disconnects it, or when the member signs out everywhere.

## Clients: metadata documents and the SSRF guard

There is no open client registration. A client identifies itself with a Client ID Metadata Document: its `client_id` is an https
URL whose JSON names the client and its redirect URIs. Fetching that URL is the only outbound request the connector makes, so it is
fenced:

- https only; the URL must be canonical, with a path and no query, fragment or user info;
- every resolved address, and the address actually connected to, must be public unicast (loopback, private, shared, link-local
  including cloud metadata `169.254.169.254`, multicast, reserved, NAT64 and 6to4 ranges are refused);
- no redirects, no proxy, 5-second timeout, 64 KB cap, `application/json` only;
- the document's `client_id` must equal its URL; only public clients (`token_endpoint_auth_method` `none`);
- successful documents are cached for 5 minutes; at most 10 uncached fetches per host per minute.

Redirect URIs match exactly (https) or by host and path for loopback http (port ignored, RFC 8252). A request whose redirect URI
the document does not declare is shown an error page, never redirected. The consent page shows the document's host first.

Operator-registered OIDC clients can also use the connector; they keep their exact redirect matching and secrets.

## Scopes and posture

`dapp:develop` requires the member's stored developer role, re-checked on every publish. `action:execute` requires the member's
explicit tick and a test-network posture, re-checked on every run and signal by the node's single posture evaluator — never by
environment name. Runs started through the connector carry the connector credential as a non-owner signing witness: each step needs
its scope explicitly, so value-moving steps that need other scopes fail.

## Out of scope in Phase 1

- Money movement of any kind, and real-value nodes for runs.
- Open dynamic client registration and confidential metadata-document clients (`private_key_jwt`).
- Token introspection and revocation endpoints (disconnect from the account page instead).
- Elicitation on the default stateless transport (writes use the recorded `agreed` path).
- Browser-based MCP clients calling `/mcp` cross-origin (no CORS on `/mcp`).
- `continue_run` and the other DevKit-only helpers.

## Since the security review

- **Guardrails for runs.** Steps that change your wallets, loans, votes, records or credentials, or that sign anything, park with
  `MEMBER_ACTION_REQUIRED` until you complete them on the node; a connector token cannot complete them. Running another member's
  workflow needs your one-time yes for that exact version. Revoking the connection stops the run's further steps.
- **No internal ids.** The token's `sub` is a per-client pairwise id; `whoami` returns only that id, a display name, your role and scopes.
- **Live entitlements.** Losing developer access or the node leaving test posture removes `dapp:develop` / `action:execute` on the next
  request and the next refresh.
- **Code replay** ends the connection the first exchange created.
- **Crash during rotation fails closed.** A refresh token is spent before its successor is written; if the node stops between the two,
  the client's refresh fails and the member signs in again. No token is ever valid twice.
- **CSRF / clickjacking.** The consent, disconnect and run-completion calls authenticate with a bearer header, not a cookie, so a
  cross-site form cannot make them; every web page is served with `frame-ancestors 'none'` and `X-Frame-Options: DENY`.
- **Request limits.** `/mcp` bodies are capped at 256 KB; the SDK's JSON reader bounds depth; tool failures return a message, never a
  stack trace. The stateless transport keeps no long-lived streams, so per-grant concurrency is bounded by the per-grant rate limit.
- **Logs.** The connector logs grant ids, client hosts and exception types only — never codes, verifiers, access or refresh tokens, or
  fetched documents (asserted by the flow test that captures all log levels).

## Approving steps (after the second review)

The approval page shows what AZOA reads from the step's frozen input — amounts, assets, wallets, recipients, the permission it signs
with — never the workflow author's labels as the headline. Approving sends a digest of exactly what was shown; a changed step or a stale
page is refused, and a step AZOA cannot describe cannot be approved. Only your own signed-in session can approve: API keys, DevKit keys,
other apps' tokens and the connector itself cannot. A workflow someone else published runs once per "Allow" (15 minutes), or always for
that version and app for 30 days if you tick it; you can withdraw that on the account page. The assistant only sees and signals runs it
started itself.
