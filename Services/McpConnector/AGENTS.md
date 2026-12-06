---
type: doc
scope: Services/McpConnector
---

# Services/McpConnector — OAuth for the public MCP connector

This node is the authorization server for its own `/mcp` (see `Mcp/AGENTS.md`). It reuses the OIDC provider's endpoints
(`connect/authorize`, `connect/token`), signing keys and frontend pages; everything connector-specific branches off on the RFC 8707
`resource` parameter. Relying-party OIDC behaviour is unchanged (Services/Oidc/AGENTS.md).

## §config

`McpConnector:*` (`McpConnectorOptions`, guarded by `McpConnectorRuntimeSafety` at startup):

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `false` | Off: no `/mcp`, no metadata, metadata-document client ids are not recognised. |
| `ResourceUrl` | — | Canonical MCP URL: resource, token audience, mapped path. https (loopback http allowed). Needs `Oidc:Issuer`. |
| `AccessTokenLifetime` | 10 min | Must not exceed `Oidc:AccessTokenLifetime` (key-rotation overlap). |
| `RefreshAbsoluteLifetime` / `RefreshIdleLifetime` | 30 d / 7 d | Grant end / per-token idle window. |
| `Stateless` | `true` | SDK stateless transport (no session affinity; no elicitation). |
| `RequestsPerMinute` | 120 | Per-token `/mcp` budget. |
| `ClientMetadata:TimeoutSeconds/MaxBytes/CacheSeconds/FetchesPerHostPerMinute` | 5 / 65536 / 300 / 10 | Metadata-document fetch limits. |

The guard checks configuration shape only; whether runs may happen is the live test posture (`OperatorAttestationPosture`), never
the environment name.

## §authorize

`OidcAuthorizeService` delegates to `McpAuthorizeService` when the connector is on and the request has `resource` or a
metadata-document `client_id`, and for any parked request whose `Resource` is set. Rules: client resolved by `IMcpClientDirectory`
(document URL or an active registered client); `redirect_uri` per `McpClientRules.RedirectMatches` (exact https, loopback http any
port) — a mismatch is never redirected to; `response_type=code`; PKCE S256; `resource` must equal the resource URL
(`invalid_target`); `prompt` only login|consent; scopes filtered to the four connector scopes plus `mcp:read`. Consent is always
shown. `CompleteAsync` refuses inactive, shell (tenant-owned) and the reserved operator accounts (invite-only stays intact: this
flow creates no account) and grants: `mcp:read`; `dapp:develop` only with the stored developer role; `action:execute` only when the
member ticked it AND the node is a test posture; `offline_access` as requested. The code carries `Resource`.

## §tokens

`mcp_access` is a third token kind beside the HS256 login JWT and the `oidc_access`/`oidc_id` relying-party tokens: ES256,
`typ=at+jwt`, `aud` = resource URL, `sub` = the member's real id (pairwise subjects are for relying parties; inside the node the
principal must resolve to the member), `scope`, `client_id`, `fid` (grant id), 10 minutes. `auth_time` on the built principal is
the grant's creation time, so `ValidatedTokenTime` and the signing fence apply the sign-out-everywhere watermark to it.
`SigningAdmissionAuthorityFactory` and `SigningAuthorityFence.Credential` admit `mcp_access` as a non-owner JWT witness: runs it
starts need every node scope explicitly, exactly like a scoped DevKit key.

`OidcTokenService.ExchangeAsync`: `refresh_token` goes to `McpTokenService.RefreshAsync`; a code with `Resource` goes to
`IssueFromCodeAsync`; a code without one plus a `resource` parameter is `invalid_target` (no passthrough). Metadata-document clients
are public (no secret allowed).

## §refresh

`mcp_grant` = one consent = one refresh family (absolute end `expires_at`, `revoked_at` + reason member|reuse|watermark).
`mcp_refresh_token` id = digest of the token (`OidcIds.CodeId`), never the token. Rotation: `TryConsumeRefreshAsync` CAS first; a
lost CAS on a consumed row is reuse and revokes the grant (every token of the family, access tokens included, since `/mcp` checks
the grant on each request). The refresh token is bound to the grant's client id; the member's watermark moving past the grant's
creation revokes it. A legitimate double-submit of one refresh token therefore also kills the family (strict by design).
Disconnect (`DELETE connect/account/connectors/{grantId}`, FirstPartyLogin) revokes the grant and the client consent row.

## §client-metadata

`McpClientMetadataFetcher` (singleton): `client_id` must be a canonical https URL with a path and no query/fragment/userinfo; an
IP-literal host must be public before any connection; the named client's primary handler is `McpOutboundAddressGuard.CreateHandler`
(no redirects, no proxy, `ConnectCallback` resolves and refuses if ANY address is non-public, then re-checks the connected peer);
5 s, 64 KB (header and streamed count), `application/json` only, `client_id` in the document equals the URL, 1-20 redirect URIs
each https or loopback http, `token_endpoint_auth_method` absent or `none`; successes cached 5 min; 10 uncached fetches per host per
minute. The consent page leads with the host (`IdnHost`, so punycode is visible); the name is the client's own claim.

## §run-policy

Owner guardrail model: an assistant may drive a workflow end to end, but anything that changes the member's profile, keys,
custody, credentials, memberships, consents, funds or data waits for the member on the node. Since RBAC Phase 1 the ENGINE owns
this (Services/Actions/Approvals/AGENTS.md): `ActionStepPolicy` classifies every step kind, `MemberApprovalGate` parks member steps
of a connector-started run and completes them on the member's `/approvals/runs/<runId>` page (session for ordinary member steps,
the AZOA Authenticator for custody and value-moving steps), and `ActionManager.StartWorkflowRunAsync` requires the member's start
confirmation for another member's workflow (`/approvals/start/<id>`). `McpRunPolicy` is the connector's read-only view of
`ActionStepPolicy`. Connector-visible behaviour is unchanged: `read_run`, `run_workflow` and `send_signal` return
`waitingForMember` (step, kind, `MEMBER_ACTION_REQUIRED`, completion URL, a node-authored sentence) and `run_workflow` answers
`MEMBER_CONFIRMATION_REQUIRED` with the confirmation URL; no connector tool approves anything.

- **`send_signal` and `read_run`** act only on runs this connection started (`ActionStepPolicy.DelegatedGrantOf(run) == caller grant`).
- **Revocation**: `ActionNodeStepHandler` refuses every further step of a run whose grant is revoked (disconnect, refresh reuse, code
  replay, sign-out-everywhere), and `SigningAuthorityFence.Credential` locks the `mcp_grant` row inside every signing admission.
- **Reserved records**: a connector run may create only ordinary records (`ActionStepPolicy.ReservedRecordRefusal`).
- **Publishing** stays allowed on any posture (`mcp_tool_audit.detail` records `posture=test|real-value`).

## §whoami

`whoami` returns the pairwise subject (`sub`), the username as display name, the dApp role, granted scopes and connection expiry.
No email, internal id, KYC state or wallet address; adding any needs its own scope.

## §review-fixes (2026-12)

- Access-token `sub` is the OIDC pairwise subject for (client, member) (`IPairwiseSubjectService`, existing pairwise secret);
  `ValidateAccessAsync` resolves the member from the grant and the reverse map.
- `Effective(grant, user)` intersects the stored scopes with what the member may hold now (developer role for `dapp:develop`, test
  posture for `action:execute`) on every refresh and every `/mcp` request.
- A replayed authorization code revokes the grant its first exchange made (`mcp_grant.code_id`, reason `code_reuse`); an exchange that
  raced a replay re-reads the code after creating its grant and revokes it.
- Connector consent no longer writes relying-party `oidc_client_consent` rows; a registered OIDC client is a connector client only with
  `oidc_client.mcp_connector=true`.
- Limits: `/mcp` per grant (else per address); `connect/token` per `client_id` (`TokenRequestsPerClientPerMinute`, 600) plus a
  per-address backstop (`RateLimiting:OAuthToken:PermitLimit`, 600) and per grant for refresh (`RefreshesPerGrantPerMinute`, 6);
  client documents per registrable domain (last two labels) and a global bucket (`ClientMetadata:FetchesPerMinute`, 60), refusals cached
  30 s, bounded counters (`McpBudget`) that never reset live keys. `/mcp` bodies are capped at 256 KB.

## §approval (re-review fixes)

Moved to Services/Actions/Approvals/AGENTS.md (§gate, §renderer, §start-confirmation): node-authored view from the handler's own
typed config, digest binding, single use, one completion path (`MemberApprovalGate`; `ActionSigningAuthorizationService` refuses
`NeedsMemberAction` for API/DevKit keys, OIDC and connector tokens), standing start confirmations listed under Connected AI tools.
