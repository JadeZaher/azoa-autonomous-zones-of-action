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
custody, credentials, memberships, consents, funds or data waits for the member on the node.

- **One classification** (`McpRunPolicy.Classes`): every `ActionNodeType` is `Auto` or `Member`; an unclassified kind is `Member`
  and fails `McpRunPolicyTests.Every_step_kind_is_classified_explicitly`. Auto: control flow (Condition, GateCheck, ComposeOutputs),
  Emit, reads (Holon/Nft/Wallet get/query, Search, UserNFTGetComposite, BlockchainExecute — an owner-scoped read of an operation),
  LoanBalance and HolonCreate (a new record in the member's own account). Member: every signing step, Wallet create/update/delete/
  set-default, LoanOpen and LoanRepaymentRecord (LoanOpen creates a LoanTracker holon plus a disbursement ledger entry in the
  member's account; it moves no value but is the member's financial record), governance proposal/vote/tally (`GovernanceVote` casts
  a vote as the member through `ConsumerGovernanceService.VoteAsync`), holon update/delete/move/clone/compose/propagate/interact and
  bundle generate/deploy.
- **Parking**: `ActionNodeStepHandler` parks a `Member` step of a run whose credential is `mcp_access` exactly like a missing signing
  authorization (`RecoveryState=NeedsMemberAction`, error `MEMBER_ACTION_REQUIRED: …`, run `AwaitingReconciliation`). The member
  completes it on `/runs/<runId>` (`McpMemberRunsController`, FirstPartyLogin only), which goes through
  `ActionSigningAuthorizationService` with the member's own first-party credential, the exact execution version and frozen-intent
  hash (a scope-less member step records `action:execute` as the member's consent). `ActionSigningAuthorizationService` refuses an
  `mcp_access` credential outright; no connector tool completes a step. `read_run`, `run_workflow` and `send_signal` return
  `waitingForMember` (step, kind, reason, completion URL, a driver-authored sentence).
- **Another member's workflow**: `run_workflow` on a workflow the caller does not own creates a pending `mcp_run_confirmation` whose
  id is SHA-256(member|workflow|published version hash) and returns `MEMBER_CONFIRMATION_REQUIRED` with `/runs/confirm/<id>`;
  nothing starts. After the member confirms on the node, `run_workflow` starts it; a different published version has a different
  id and asks again. Owned workflows start immediately.
- **`send_signal` and `read_run`** act only on runs the member started (`run.UserId == caller`).
- **Revocation**: the connector credential carries `McpGrantId`; `ActionNodeStepHandler` refuses every further step of a run whose
  grant is revoked (disconnect, refresh reuse, code replay, sign-out-everywhere), and `SigningAuthorityFence.Credential` locks the
  `mcp_grant` row inside every signing admission.
- **Publishing** stays allowed on any posture (`mcp_tool_audit.detail` records `posture=test|real-value`): a connector run of a
  published workflow cannot complete a consequential step without the member.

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

- **What the member approves is written by the node, from what the handler executes.** `McpStepRenderer.Typed<T>` runs a
  duplicate-key guard (`ActionNodeConfigRegistry.HasDuplicateKeys`, case-insensitive, any depth — also refused at publish time in
  `ActionNodeConfigRegistry.Validate`), then the handler's own `ActionNodeConfig.TryDeserialize<T>` (strict options, unknown members
  refused) into the kind's registered config type. Rendered kinds: WalletDelete/HolonDelete (`IdConfig`), WalletSetDefault,
  WalletCreate, HolonMoveSubtree, LoanOpen, GovernanceVote (currently blocked by `NotEnabledActionNodeTypes` anyway) and Transfer (NFT;
  a present FeeAuthorization makes it not approvable). `Coverage` lists, per config type, every property rendered or declared not to
  affect the action; `Every_config_property_of_a_rendered_kind_is_rendered_or_declared_irrelevant` fails on a new field. Every
  reference (wallet, record, recipient, proposal, new parent) must resolve or the step is not approvable; no blanket "moves money"
  statements. All other member kinds are in `NotApprovableHere` (Refund among them: it acts on the source transfer resolved from
  earlier executions, so it may not reuse the transfer renderer); `Every_member_step_kind_is_rendered_or_explicitly_not_approvable_here`
  keeps the two lists complete. Shared renderers: WalletDelete and HolonDelete share `IdConfig` parsing (their handlers both take
  `IdConfig.Id`) but have separate renderers (wallet vs record resolution). No kind resolves a value at execution time that the
  renderer does not (no default-wallet or balance lookups among rendered kinds), so the digest over the rendered facts covers
  everything the handler acts on.
- **Bound to what was shown.** The view returns `Digest = H(run, step, kind, frozen-input hash, title, facts)`; approving must send it;
  `CompleteStepAsync` re-renders and refuses on mismatch. Single use: the authorization store's CAS needs `signing_authority_json = NONE`.
- **One completion path.** `ActionSigningAuthorizationService` refuses `NeedsMemberAction` unless called with `memberApproval` (only
  `McpMemberRunService`) by a `Jwt`/`login` credential with no acting tenant: API and DevKit keys, OIDC and connector tokens are refused,
  including on `POST api/action/executions/{id}/signing-authorization`.
- **Registering that service (it was never registered, so its route 500ed)** now lets the run's own actor authorize a node parked
  `NeedsParticipantAuthorization`/`NeedsOperator` that has a non-empty signing-scope contract, with fresh credential evidence and the
  fences — the documented intent of the participant flow, nothing broader.
- **Assistant visibility.** `read_run` and `send_signal` act only on runs whose witness carries the caller's own grant id
  (`OnThisConnection`): a run started with a normal session never parks, so the assistant may not feed it. Signal payloads are only a
  "delivered" marker (`ActionStepPayload.SignalPayload`); no input binding reads them. Tool results project runs to id, workflow id,
  status and times; no member id, tenant, origin or snapshot.
- **Another member's workflow.** Default confirmation = this run only: random id bound to member, workflow, version hash and the asking
  grant, 15 minutes, spent by the run it allowed. "Always allow this version for this app" = standing for 30 days for that grant, listed
  under Connected AI tools, withdrawable, voided when the connection is revoked. At most 5 pending requests per grant and 10 new ones per
  hour. The view describes the confirmed version (the published definition whose hash matches; otherwise "no longer published").
