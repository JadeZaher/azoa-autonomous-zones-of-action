---
type: plan
track: node-operator-connector_20261213
created: 2026-12-13
---

# Plan: node operator connector

Spec: `spec.md` (decisions D1-D9, threat model, OD-1..OD-4). Baseline origin/main `6122bcf0` (GL-19 merged as #133). P0 critic verdict: REVISE, edits F1-F9 folded in.

## Owner hard requirements (binding acceptance criteria for the whole track)

- **HR-1 Scoped permissions.** Scopes are `node:<permission>` 1:1 with `Core/NodeAdminPermissions.cs`; least privilege
  default (`node:read` bundle); consent lists every scope; effective scope = granted ∩ live RBAC on every call (token
  can never exceed RBAC); irreversible/money scopes separate and opt-in, unchecked by default; server-side,
  deny-by-default enforcement per tool call; a table-driven test proves **every** registered tool is refused
  without its scope, and an architecture test fails if any tool lacks a declared permission.
- **HR-2 E2E (split, F7).** Only third-party edges faked (chain rail = simulated/devnet, clock, email).
  - **Core E2E** (`tests/AZOA.WebAPI.IntegrationTests/McpNodeConnector/NodeConnectorCoreE2ETests.cs`, real Surreal,
    in CI): DCR → authorize + PKCE + consent (passkey + mandatory TOTP) → token → `tools/list` filtered by scope →
    read tool → write with `reason`+`confirm` → elevated call `STEP_UP_REQUIRED` → ticket approval → retry once →
    non-admin invite path → node-admin invite happy path behind a ticket (OD-4) → escalation refusal → revoke → next call 401 and refresh refused.
  - **Genesis leg** (`NodeConnectorGenesisE2ETests.cs`): ticket-approved `platform_genesis_authorize_and_accept` on
    the simulated rail with both fences passing; separate job so a rail flake never masks the core flow.
  - **Real dev-node smoke**: `tools/dev-node/smoke/node-connector.e2e.ts` (Playwright drives browser consent and
    approval incl. TOTP from a test seed) run by CI job `node-connector-devnode-e2e` against `tools/dev-node`.
  - **Fence-age AC** is a fence-level test with an injected witness (approval 10 min + 1 s old → fence throws), not
    a sleep in E2E.
- **HR-3 Security.** Threat model (spec) kept current; per-phase gate = `/security-review` + an independent reviewer
  (`oh-my-claudecode:security-reviewer` opus or `/codex:rescue`), verdict recorded in `metadata.json`
  `review_ledger`; audit row for every tool call; rate limits; 5-min tokens + rotating refresh; revocation; no
  secrets/keys over MCP (output-scan test); prompt-injection and confused-deputy mitigations each have a test.

## Phases

### P0 Decisions + contract (owner + critic)
- OD-1..OD-4 all settled (spec "Owner decisions"); only the passkey-primary assumption remains.
- `oh-my-claudecode:critic` (opus) on spec.md: REVISE, F1-F9 folded 2026-12-13; re-review before P1.
- Critic pass 2: REVISE, R1-R7 folded; `StepUpApprovalService` reuse rejected (R2, spec D4.6).
- Freeze shared contract §C below.
- AC: decisions recorded in metadata.json; critic verdict in review_ledger.

### P1 Shared tool manifest (lane C-tools)
- Extract tool definitions to `tools/node-admin-tools/manifest.json` (+ schema), generated from/checked against the
  C# route map; stdio `tools.ts` consumes it with zero behaviour change.
- Each entry: name, description, inputSchema, `permission`, `class` (read|write|consequential|irreversible),
  route, pick-list, annotations.
- AC: stdio test suite green unchanged; drift test covers the manifest; architecture test: every entry has a known
  permission; no entry for root/owner/secret reads.
- Flow tests: stdio flows already in `tools/azoa-node-mcp/test` re-run as the regression seam.
- AC: `keys.rotate`, `catalog.manage`, root and node-owner have no manifest entry; webhook-secret fields absent from
  every pick-list.
- Gate: `/security-review` + independent reviewer (manifest is a security boundary: permissions live here).

### P2 Authorization server: operator grants (lane A-auth)
- `NodeOperatorConnectorOptions` + startup guard; protected-resource metadata for the operator resource; RFC 7591
  DCR endpoint (public clients only, rate limits, 24 h expiry of unused).
- `McpAuthorizeService` branch for the operator resource: requires an operator BFF session + fresh TOTP (OD-1),
  refuses root/break-glass, offers only held permissions, elevated unchecked.
- `node_mcp_access` issuance/validation, grant `kind=node`, refresh 8 h / 1 h with reuse revoke;
  `OnTokenValidated` refuses `node_mcp_access` off-endpoint; operator endpoint refuses every other token kind.
- Operator UI: consent page (host first, grouped scopes), Connected harnesses list with revoke.
- **Node-admin passkey enrolment + mandatory TOTP enforcement (F3):** WebAuthn enrolment bound to the admin;
  operator app browser sign-in = passkey + authenticator TOTP; consent and approval always re-check TOTP;
  every enrol/remove/failure audited. Recovery = **reset only** (R1): reset needs dominance + a per-action ticket;
  the target re-enrols via one-time link + fresh TOTP; root can reset, never enrol. Separate failure budgets for
  sign-in, consent and approval (R6). Legacy reserved-operator password login unchanged (break-glass, cannot consent).
- Consent creates the grant's `node_admin_session` (R3): idle ≤ 1 h, absolute ≤ 8 h. It and every per-ticket
  approval `node_admin_session` of that grant are revoked on grant revoke, refresh-reuse, lockout, sign-out-everywhere.
- AC: revoke the grant within 10 min of an approval, retry the approved call → refused (approval session dead).
- AC: sign-in, consent and approval each refused without a valid TOTP; lockout after 5 sign-in failures; 5 approval
  failures do not lock sign-in; `admins.manage`-only admin resetting a node-owner's passkey → `DOMINANCE_REQUIRED`;
  no passkey is ever bound by anyone but the target (enrol API rejects any other caller, root included); after grant
  revoke the consent session row is dead (revoked_at set).
- AC/flow tests (integration, real Surreal): DCR→authorize→token happy path; member token at operator endpoint
  401; `node_mcp_access` at any `/api` route 401; requested scope beyond RBAC filtered; root refused; refresh reuse
  revokes family; role removal narrows next call; revoke → 401.
- Gate: `/security-review` + security-reviewer (opus). Non-negotiable (auth).

### P3 Operator MCP endpoint + read/write tools (lane B-endpoint)
- Map `/mcp/node` (stateless Streamable HTTP, policy `NodeOperatorConnector`, scheme `NodeMcpAccess`); register
  tools from the manifest; in-process calls as the admin with effective-scope permissions; `tools/list` filtered by effective scope.
- In-process `NodeAdminCaller.Permissions` = effective scope (F1); architecture test fails on any null caller on
  the connector path.
- Per-call: effective-scope check, `reason`/`confirm` validation, connector-enforced 10-min recency on the consent
  `node_admin_session` (in-process calls bypass `RecentNodeOperatorSession`, R3) else `STEP_UP_REQUIRED`, audit row (fail closed on writes), rate limits (60/min, 6 writes/min).
- AC/flow tests: table-driven "every tool refused without its scope" (HR-1); tools/list matches scope; read tool
  returns pick-listed fields; write without `confirm` refused before any manager call (assert no DB row);
  audit row per call incl. denied; output-scan test for registered secrets across every tool; injection test: a
  node-sourced string containing tool-call instructions is returned as data and triggers nothing.
- AC (F1): node-owner token granted only `invites.manage`+`admins.manage` inviting role `operations` →
  `ESCALATION_REFUSED` (PlatformInvitationService.cs:82-84 path, effective scope); same refusal for role-create and
  dapp-role assign with a role wider than the effective scope.
- AC (R3): a write at consent + 10 min 1 s → `STEP_UP_REQUIRED`.
- AC (F5): every route flagged `RequireRecent` reached via `api_get` returns `STEP_UP_REQUIRED` without a session
  < 10 min old (table-driven from the route map); `kyc.read`/`users.read`/`money.read` absent from the default grant.
- Gate: `/security-review` + independent reviewer.

### P4 Step-up tickets, caps, genesis (lane A-auth + B-endpoint; GL-19 merged, unblocked)
- Dedicated `node_action_ticket` store (R2; not `StepUpApprovalService`): digest = SHA-256 of RFC 8785 JCS over
  {tool, args incl reason, admin, grant, resource URL, network from server state, quote id/version, server state
  version — per tool from the manifest, target row revision (R4)}; TTL 5 min from creation; 3/10 min per admin; approver must equal ticket admin; CSRF-protected confirm
  POST only; operator UI **Pending approvals** list showing ticket id.
- Approval creates a short-lived `node_admin_session` bound to the ticket; witness = `TokenUse=node_admin` + its
  revision evidence, `ActorUserId = NodeOperatorIdentity.UserId`; satisfies `PlatformGenesisFence.cs:26-27` and
  `SigningAuthorityFence.cs:161-185` unmodified (no diff to either file is an AC).
- Ticket consumed in the same Surreal transaction as the effect; ticket id = idempotency key; for rail effects
  ticket id = operation `RequestKey` → `FungibleCreationIdentity.OperationId` (R5).
- Caps (`NodeOperatorConnector:Caps`): per admin (per-action and 24 h per asset across grants) and per node for
  genesis; quote binding for money/genesis.
- Genesis tools from GL-19 added to manifest; remote `platform_genesis_authorize_and_accept`.
- AC/flow tests: elevated call → STEP_UP_REQUIRED → approve → retry ok; two concurrent identical calls → exactly
  one effect and exactly one rail operation (R5); approver ≠ ticket admin refused; approval via GET or without CSRF token refused; changed args, network
  or quote version after approval refused;
  ticket replay refused; expired ticket refused; over-cap refused before any rail call; quote mismatch refused;
  over-cap across two grants of one admin refused; genesis authorize-and-accept on simulated rail end to end with
  fences passing; fence-level injected-witness test: approval older than 10 min fails (proves no loosening).
- Gate: `/security-review` + security-reviewer (opus) + `/codex:rescue` (money + irreversible).

### P5 E2E join + docs + release
- HR-2: core E2E + genesis leg in CI; `node-connector-devnode-e2e` job runs
  `tools/dev-node/smoke/node-connector.e2e.ts` (Playwright) against `tools/dev-node`.
- Docs (owned by B-endpoint): `Mcp/AGENTS.md` §node, `Services/McpConnector/AGENTS.md` §node-grants, `docs/connector/operator.md`
  (how to add by URL in claude.ai / Claude Code), threat model refresh, RUNBOOK entry (enable flag, revoke all).
- AC: full test/lint/typecheck sweep once; E2E green in CI; owner live drill on Railway staging adding the
  connector from claude.ai.
- Gate: final adversarial review of the joined branch; verdict recorded.

## §C Shared contract (frozen at P0)
- Scope grammar `node:<permission>`; bundle `node:read`; elevated list = spec D3.
- Token claims: `token_use=node_mcp_access`, `aud`, `sub`, `scope`, `client_id`, `fid`, `auth_time`.
- Program.cs: A-auth owns auth/ratelimit regions; B-endpoint adds the `/mcp/node` mapping only via
  `Mcp/McpServerSetup.cs` (`MapNodeOperatorConnector`), and A-auth adds the single call line in Program.cs at the
  hand-off (B-endpoint never edits Program.cs).
- `tests/AZOA.WebAPI.IntegrationTests/McpConnector/McpConnectorHost.cs` is owned by A-auth; B-endpoint consumes it
  read-only or subclasses it under `McpNodeConnector/`.
- Tool error codes: `PERMISSION_DENIED`, `ESCALATION_REFUSED`, `STEP_UP_REQUIRED {ticketId, approveUrl, summary}`, `CONFIRM_REQUIRED`,
  `CAP_EXCEEDED`, `QUOTE_MISMATCH`, `RATE_LIMITED`.
- Manifest schema (P1) is the only source of tool permission and class.

## Commit strategy
One branch per lane (`feat/node-connector-tools`, `-auth`, `-endpoint`), conventional commits, squash-merge per
phase after its gate verdict. GL-19 is on main (6122bcf0); no rebase dependency.

## Review ledger
Recorded in `metadata.json` → `review_ledger`; a phase without a verdict is unreviewed, not done.
