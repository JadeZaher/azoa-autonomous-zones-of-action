---
type: spec
track: node-operator-connector_20261213
created: 2026-12-13
status: pending
related:
  - node-admin-rbac-cli_20261018
  - ops-postlaunch-hardening
---

# Node operator connector (remote MCP for node admins)

## Why

Node admins can drive a node from an AI harness today only through `tools/azoa-node-mcp`, a local stdio server that
holds the admin's Ed25519 key file and TOTP seed on the harness machine (tools/azoa-node-mcp/AGENTS.md §session,
§secrets). That excludes claude.ai and other URL-added clients, and puts long-lived admin secrets on whatever box runs
the harness. The owner wants a **connector**: an OAuth-protected remote MCP endpoint served by the node that an MCP
client adds by URL, including login, with permissions no wider than the admin's RBAC.

## Ground truth (origin/main 6122bcf0)

- `/mcp` is the **member** connector (Mcp/AGENTS.md): Streamable HTTP, ModelContextProtocol.AspNetCore 1.3.0,
  scheme `McpAccess`, ES256 `mcp_access` tokens, `aud` = `McpConnector:ResourceUrl`, grant/refresh family store
  with reuse detection (Services/McpConnector/AGENTS.md §tokens, §refresh), CIMD client ids with SSRF guard
  (§client-metadata), per-grant rate limit (Program.cs:823-842). `McpAuthorizeService.CompleteAsync` **refuses the
  reserved operator account**, and Program.cs:222 fails `mcp_access` on every non-`/mcp` route. Both rules stay.
- `tools/azoa-node-mcp` (stdio): lazy key-signed challenge + TOTP login, 8-min re-login before writes, GET
  allow-list generated from the C# route map with a drift test, `reason` on every write, `confirm === true` on
  consequential writes, JSONL activity log, scrub. `allowlist.ts:20` refuses the `mcp` path outright.
- RBAC: `Core/NodeAdminPermissions.cs` (admins.*, roles.*, audit.read, governance.*, kyc.*, users.*,
  tenants.keys.mint, money.read/operate, platform.genesis, recovery.operate, keys.rotate, catalog.manage,
  custody.wallets.read/create/manage, invites.manage), error codes `STEP_UP_REQUIRED`, `PERMISSION_DENIED`,
  `ESCALATION_REFUSED`. Decision D-M1 (node-admin-rbac-cli track): recent login on every authenticated node-admin write.
- Recency: `RecentNodeOperatorSession` policy; `PlatformGenesisFence.Operator` (Core/Surreal/PlatformGenesisFence.cs:33)
  throws unless the credential's `IssuedAt` is within 10 min, inside the definition transaction.
- Operator BFF: operator JWT lives only in an HttpOnly cookie (frontend/src/app/operator/AGENTS.md).
- GL-19 merged (#133, 6122bcf0): `POST api/admin/platform-token/creation/{id}/authorize-and-accept`
  (Controllers/Admin/PlatformTokenController.cs) and stdio `platform_genesis_*` tools.
- In-process RBAC checks skip when there is no caller: `PlatformInvitationService.cs:82-84` runs the admins.manage +
  `NodeAdminInvariants.Escalates` check only `if (caller is not null && ...)`. A connector path that passes a null
  caller or the admin's full RBAC would silently widen authority (critic F1).
- Signing fences: `PlatformGenesisFence.cs:26-27` and `SigningAuthorityFence.cs:161-185` (`NodeAdminSession`,
  `IsNodeAdminEvidence`; `Kind=Jwt` verified at `SigningAuthorityFence.cs:74-77` + `IsNodeAdminEvidence`) require
  `Kind=Jwt` with `TokenUse=node_admin`, the operator actor id, and a live `node_admin_session` row with
  matching admin/session revisions, locked in the effect's transaction.
- `Services/StepUp/StepUpApprovalService.cs`: tenant/user/device/OIDC-shaped approval records
  (`StepUpApprovalService.cs:84-99`, `StepUpRecords.cs:101-111`); node admins have no tenant, member user or device,
  so it is not reused (D4.6).
- `McpAuthorizeService.cs:142` refuses the reserved operator id at consent; that stays.

## Decisions (settled; see "Owner decisions")

### D1 Transport
A **second, separate** Streamable HTTP MCP endpoint on the node: `NodeOperatorConnector:ResourceUrl`
(default `<origin>/mcp/node`), off by default (`NodeOperatorConnector:Enabled=false`), its own protected-resource
metadata document, its own auth scheme `NodeMcpAccess`, its own rate-limit policy. Stateless transport (parity with
`/mcp`). Not a mode of `/mcp`: separate audience means a member token can never be replayed at the operator endpoint
and vice versa, and either can be disabled independently.

### D2 Auth: OAuth 2.1 + PKCE S256 + client registration, reusing the connector authorization server
- Same `connect/authorize` / `connect/token`, branching on RFC 8707 `resource` = the operator resource URL.
  Client identification: CIMD (existing fetcher + SSRF guard) plus RFC 7591 dynamic client registration (DCR) for
  clients that do not support CIMD (claude.ai and Claude Code both still use DCR today). DCR-registered clients are
  public (no secret), redirect rules = `McpClientRules.RedirectMatches`, registration rate-limited per IP, unused
  registrations expire after 24 h.
- **Login at authorize time** happens on the operator web surface (operator BFF), not in the harness. Owner
  decision (OD-1, settled): **authenticator-app TOTP is mandatory** on every connector consent, every per-action
  approval, and every node-admin browser sign-in to the operator app. Primary browser factor: a **passkey
  (WebAuthn) bound to the node admin** (assumption, medium reversal cost; alternative password + TOTP). The harness
  never sees a password, key, passkey, TOTP seed or code.
- **Passkey recovery (R1):** recovery only **resets** the factor. The target admin re-enrols themselves through a
  one-time link + fresh TOTP; nobody else can bind a passkey to them. Reset needs dominance over the target
  (`DOMINANCE_REQUIRED`, Core/NodeAdminPermissions.cs:96) and a per-action ticket; root can reset, never enrol.
- **Failure budgets (R6):** sign-in, consent and approval TOTP failures are counted separately, so a flood of
  approval prompts cannot lock the admin out of sign-in.
- Issues a **distinct token kind** `node_mcp_access`: ES256, `typ=at+jwt`, `aud` = operator resource URL,
  `sub` = node-admin id, `scope` = granted node scopes, `client_id`, `fid` (grant id), `auth_time` = consent time,
  lifetime **5 min**. Never an `mcp_access` (member) token, never the HS256 operator JWT. `OnTokenValidated` fails
  `node_mcp_access` on every route except the operator MCP endpoint (mirror of Program.cs:222), and the operator
  endpoint accepts nothing else.
- Refresh: reuse `mcp_grant`/refresh-family machinery with a `kind=node` discriminator; absolute 8 h, idle 1 h
  (tighter than member 30 d / 7 d), rotation with reuse => revoke family. Refresh never extends `auth_time`.
- Every request re-checks: grant live, admin active and not locked, admin's **live** RBAC permissions (C2 of the
  RBAC track: server-side sessions + live perms), sign-out-everywhere watermark. Effective scope =
  granted scopes ∩ live RBAC permissions, computed per call; a role revoked mid-grant takes effect on the next call.
- **In-process caller (F1, binding):** the connector builds `NodeAdminCaller` with `Permissions` = the effective
  scope, never the admin's full RBAC. Every manager/service call on the connector path receives a non-null caller;
  an architecture test fails if any connector code path passes `caller: null`. Escalation checks
  (`NodeAdminInvariants.Escalates`) therefore compare against the effective scope.

### D3 Scopes = RBAC permissions, 1:1 (hard requirement)
Scope string `node:<permission>` for each `NodeAdminPermissions` constant (e.g. `node:audit.read`,
`node:money.operate`). Rules:
- Consent can only offer scopes the admin currently holds; requesting more is filtered (never widened), and the
  consent screen lists each scope by plain name, grouped Read / Write / **Irreversible or money** (unchecked by default).
- Default grant when the client asks for nothing specific: `node:read` bundle = the non-sensitive read permissions
  the admin holds (`admins.read`, `roles.read`, `audit.read`, `governance.read`, `custody.wallets.read`).
  `kyc.read`, `users.read` and `money.read` (PII / financial) are **opt-in**, never bundled. Least privilege by default.
- **Elevated scopes** (separate, explicit opt-in, never in a bundle): `money.operate`, `recovery.operate`,
  `platform.genesis`, `admins.manage`, `roles.manage`, `users.roles.assign`, `keys.rotate`, `tenants.keys.mint`,
  `custody.wallets.manage`, `invites.manage`, `kyc.decide`, `kyc.configure`, `governance.write`.
  (`keys.rotate` and `catalog.manage` are never grantable, below.)
- **Never grantable over MCP**: `root` / break-glass, node-owner role assignment, `keys.rotate` (settled: never,
  in any form) and `catalog.manage`. Root accounts cannot complete operator connector consent at all.
- Enforcement is server-side, per tool call, deny-by-default: each tool declares its required permission in the
  shared tool table; a tool with no declared permission is not registered. `tools/list` returns only tools whose
  permission is in the effective scope. A call to an unlisted tool returns `PERMISSION_DENIED`; it is also refused by
  the existing controller/manager RBAC check (defence in depth, the tool never bypasses the API's authorization).

### D4 Step-up for consequential/irreversible tools (how "recent login" is satisfied)
A connector cannot type a TOTP and must not hold one. Model: **per-action approval ticket** (OD-2, owner-settled).
1. Tool call with an elevated permission and `confirm: true` → server computes
   `actionDigest` = SHA-256 of the **RFC 8785 (JCS) canonical JSON** of `{tool, args (including reason), adminId,
   grantId, resourceUrl, network (from server state), quoteId + quoteVersion (when present), serverStateVersion}`.
   `serverStateVersion` is defined **per tool in the manifest** as the target row's revision (e.g. the custody
   wallet's or creation's revision), never a node-wide counter.
   No approved ticket → `STEP_UP_REQUIRED {ticketId, approveUrl, summary}`.
2. The admin opens the operator UI. The canonical **Pending approvals** list shows every open ticket by ticket id,
   so the link in chat is a convenience, not the only route. Approval = passkey session + **mandatory fresh TOTP** +
   an explicit confirm **POST** with CSRF protection (never a GET side effect), against a server-rendered summary built
   from the server's own parse of the args. The approver admin must equal the ticket's admin.
3. Ticket (`node_action_ticket`): single use, TTL 5 min **from creation**, bound to the digest. Approval creates a
   **real short-lived `node_admin_session`** (≤ 10 min, bound to the ticket id) for that admin (F2).
4. The harness retries the identical call. The ticket is consumed **in the same Surreal transaction as the effect**
   (ticket id = idempotency key): two concurrent identical calls produce exactly one effect. For effects that call a
   rail, the ticket id is the operation `RequestKey`, which becomes `FungibleCreationIdentity.OperationId`
   (Helpers/FungibleCreationIdentity.cs), so concurrency yields one rail operation. The credential witness is
   `TokenUse=node_admin` + that session's revision evidence, `ActorUserId = NodeOperatorIdentity.UserId`, `IssuedAt` =
   approval time. This satisfies `PlatformGenesisFence.cs:26-27` and `SigningAuthorityFence.cs:161-185`
   **unmodified**; no fence is loosened or special-cased for the connector.
5. **One session model (R3).** Consent (passkey + mandatory TOTP) creates a `node_admin_session` for the grant.
   Lifetime: idle ≤ 1 h (refresh idle), absolute ≤ 8 h (grant absolute). It, and every per-ticket approval
   `node_admin_session` created under the grant, is revoked on grant revoke, refresh-reuse family revoke, admin lockout/deactivation and sign-out-everywhere. Non-elevated writes go through
   `SigningAuthorityFence` with this session's revision evidence while its auth time is < 10 min old; after that
   they need a ticket. In-process calls bypass the `RecentNodeOperatorSession` policy, so **the connector enforces
   the 10-min recency itself** before every write and every `RequireRecent` read. D-M1 holds.
6. Implementation (decision R2): a **dedicated `node_action_ticket` store**, not `StepUpApprovalService`. Reason:
   that service is tenant/user/device/OIDC-shaped (`StepUpApprovalService.cs:84-99`, `StepUpRecords.cs:101-111`) and
   node admins have no tenant, member user or device; bending it would couple two trust domains. The device path is
   untouched.
7. MCP URL-mode elicitation may surface the link where supported; the `STEP_UP_REQUIRED` result is the baseline.

### D5 Tool surface: one shared definition module
Extract the stdio tool table (`tools/azoa-node-mcp/src/tools.ts`, plus genesis tools from GL-19) into a
language-neutral manifest `tools/node-admin-tools/manifest.json` (name, description, input JSON schema, required
permission, write/consequential/irreversible class, route binding, response pick-list), generated/checked against the
C# route map like `route-allowlist.json` (drift test). Consumers: the stdio server (TS) and the remote endpoint (C#,
in-process calls to the same managers the controllers use, as a non-null `NodeAdminCaller` whose permissions are the
effective scope (D2/F1); no token forwarded, no loopback HTTP). Because in-process calls bypass the
`RecentNodeOperatorSession` policy, the connector enforces the 10-min recency itself (D4.5). `api_get` is offered remotely only over the same generated GET allow-list, minus
secret-returning reads (webhook secrets are never returned by any tool). GETs the route map flags `RequireRecent`
return `STEP_UP_REQUIRED` unless backed by a session < 10 min old, with an AC for every such route. Initial remote set: whoami, node_status, custody_wallets_list/create/update/archive/
transfer_custodian, invitations_list/create/revoke, money_read, money_recover, audit_tail, audit_verify, api_get,
platform_genesis_status/quote/authorize_and_accept.

### D6 Confirm semantics for irreversible mainnet actions
- Every write needs `reason` (1-500 chars, logged). Consequential and irreversible tools need `confirm: true`
  (schema-level `const: true`) AND a ticket (D4). Tool annotations: `destructiveHint`, `readOnlyHint` set honestly.
- Irreversible money/genesis tools also require **server-side binding and caps**: the args must include the exact
  quoted figures (`quoteId`, `amount`, `asset`, `network`) and the server refuses if they differ from the server's
  current quote or exceed `NodeOperatorConnector:Caps`. Caps are **per admin** (per-action max and 24 h total per
  asset, summed across all that admin's grants) and, for genesis, **per node** (one authorize-and-accept per ticket
  and per node per 24 h). Caps cannot be raised over MCP.
- Mainnet vs devnet is shown on the approval page from server state, never from args.

### D7 Audit
Every operator connector tool call (ok, denied, step-up, error) writes an audit row through the existing node-admin
audit chain (`audit_verify` covers it): admin id, grant id, client id + host, tool, required permission, args digest,
reason, ticket id, outcome, latency. Args are stored redacted per the tool's pick-list. Grant/consent/refresh/revoke/
ticket approve events are audited too. Audit write failure on a write tool = the write is refused (fail closed);
on reads follows D-M2 (best effort + critical log).

### D8 Revocation and limits
- Revoke: operator UI "Connected harnesses" list (per grant: client host, scopes, last used, revoke), admin self-
  revoke, `admins.manage` holders revoke another admin's grants, root revokes all; admin deactivation, lockout, role
  change and sign-out-everywhere revoke or narrow on next call. Revocation takes effect on the next request
  (grant checked per call).
- Rate limits: per grant 60 req/min overall, 6 writes/min; per admin 3 step-up tickets/10 min and 3 active
  grants (OD-3); token endpoint and DCR budgets reuse `TokenRequestsPerClientPerMinute` / per-IP limits.

### D9 Out of scope, permanently
No mnemonic, seed, private key, TOTP seed, passkey material, API secret, webhook secret, or signing operation that
returns key material ever crosses the operator connector. The only one-time secret returned is a non-admin
`inviteUrl` (OD-4, settled). `keys.rotate` and `catalog.manage` are never grantable. No
generic SQL/Surreal reader. No root/break-glass. No node-owner assignment. No tool that creates or rotates the
connector's own caps or limits. The stdio server keeps working unchanged for local/CLI users.

## Threat model

| Threat | Vector | Mitigation |
| --- | --- | --- |
| Prompt-injected harness | Untrusted text (user content, logs, audit rows) tells the model to transfer funds / invite an admin | Elevated scopes opt-in; consequential tools need a browser ticket the human approves against a server-rendered summary; caps; changed args invalidate the ticket; tool outputs mark node-sourced free text as data |
| Token theft | Leaked access/refresh token from harness logs or client storage | 5-min access, rotating refresh with reuse→family revoke, 8 h absolute; tokens alone cannot run elevated tools (ticket needs TOTP in browser); revoke UI |
| Confused deputy | Harness/client tricks node into acting with another principal's authority; member token at operator endpoint | Separate audience + token kind; `sub` is the admin; in-process calls as that admin, no token forwarding; effective scope ∩ live RBAC per call; redirect URI exact match; PKCE; `resource` required |
| Malicious client registration | DCR/CIMD client impersonating Claude | Consent leads with client host (IdnHost); DCR rate-limited; operator can block a client id; consent always shown |
| Consent phishing | Attacker sends admin an authorize link for attacker's client | Host-first consent, scopes listed, elevated unchecked by default, audit + notification of new grant to the admin |
| Privilege widening | Grant outlives role change; null/full-RBAC in-process caller | Live RBAC intersection per call; `NodeAdminCaller.Permissions` = effective scope; null caller = architecture-test failure |
| Ticket race | Two concurrent identical calls | Ticket consumed in the effect's transaction; ticket id = idempotency key |
| Replay of approval | Reuse a ticket for a second transfer | `node_action_ticket` consumed in the effect's transaction, digest-bound, 5-min TTL from creation; for rail effects ticket id = operation RequestKey → `FungibleCreationIdentity.OperationId`, so one rail operation |
| Approval-prompt lockout | Injected harness spams approvals to burn the admin's TOTP strikes | Separate failure budgets per surface (sign-in, consent, approval); approval failures never lock sign-in |
| Secret exfiltration | Tool output contains secrets | Response pick-lists; secret-returning reads excluded from allow-list; scrub as defence in depth; tests on real output |
| DoS / lockout | Harness loops logins or step-ups | No TOTP in harness; ticket and write budgets; login lockout unchanged |

## Owner decisions

Settled:
- **OD-1 Consent login factor (owner, 2026-12-13): "enforce an authenticator check on the app as well".**
  Authenticator-app TOTP is mandatory on every connector consent, every per-action approval, and every node-admin
  browser sign-in to the operator app. Primary browser factor = passkey bound to the admin (assumption, medium
  reversal cost; alternative password + TOTP).
- **OD-4 Invite URLs (owner, 2026-12-13).** Non-admin invites return the one-time URL. Node-admin invites are
  allowed via the connector ONLY behind a per-action step-up ticket (D4) AND with `invites.manage` + `admins.manage`
  in the effective scope AND the invited role's permissions ⊆ effective scope (F1; `NodeAdminInvariants.Escalates`
  against the effective scope, never a null caller). node-owner is never invitable.
- **OD-2 Step-up model (owner, 2026-12-13):** per-action approval ticket (D4).
- **OD-3 Grant limits (owner, 2026-12-13):** 3 active grants per admin; rotating refresh, 8 h absolute / 1 h idle.

Open: none. Remaining assumption: passkey as the primary browser factor (OD-1; medium reversal cost).

## Assumptions (unasked; default and reversal cost)
- (R6) The legacy reserved-operator password login stays as break-glass, unchanged in this track, and still cannot
  grant connector consent (`McpAuthorizeService.cs:142`). TOTP/passkey enforcement applies to named node admins (low).
- ModelContextProtocol.AspNetCore 1.3.0 supports mapping a second endpoint with its own auth policy (low; verify in P1).
- Grant store gains a `kind` column rather than a new table (low).
- Operator UI pages live under `frontend/src/app/operator/` and keep the HttpOnly-cookie BFF boundary (low).
