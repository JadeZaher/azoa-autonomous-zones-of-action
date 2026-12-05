---
type: doc
scope: docs/node-operations
---

# Identities and roles

## Operator-side identities

| Identity | Authenticates with | Reaches | Audit trail | Notes |
|---|---|---|---|---|
| Legacy operator (reserved login `NodeOperator__*`) | one username + password at `/operator/login`; API route `POST /api/operator/session` | the web console and every operator route it always had | domain audits say `legacy-operator`; custody writes chain a row; the generic per-route filter row is for named admins only | one shared secret; sessions 5-30 min (default 20); "Revoke all operator sessions" is the incident action (`frontend/src/app/operator/AGENTS.md` §Trust boundary) |
| Break-glass root | Ed25519 key (`NodeAdmin__RootPublicKeys`), no TOTP | people management only | chained | cannot touch money, KYC, governance, genesis, recovery, custody wallets; never a custodian (`Core/NodeAdminPermissions.cs:44-46`) |
| Named node admin | Ed25519 key + TOTP via the `azoa-node` CLI (or an MCP server wrapping it) | `api/node-admin/*` and operator routes mapped to a permission | every write chained: intent row before, outcome after; every denial chained | session 5-30 min (default 15); writes need a login within the last 10 minutes or the API answers `STEP_UP_REQUIRED` (`Services/NodeAdmin/AGENTS.md` §token-validation, §route-permission-map) |

Named admins have **no web console**; the console is driven by the legacy operator (`docs/NODE-HOST.md:883-885`).
A named admin acts "as" the reserved operator subject on operator code paths; the audit records the real actor
(`Services/NodeAdmin/AGENTS.md` §operator-actor).

CLI commands, verified against `tools/azoa-node-cli/README.md` and `src/cli.ts`: `keygen`, `profile add|list|use`, `login [--root]`,
`logout`, `whoami`, `sessions list|revoke`, `admins list|show|create|suspend|reactivate|revoke|activate|roles|revoke-sessions`,
`operator create`, `roles list|create|update|delete`, `keys add|revoke`, `mfa reset`, `enroll`, `root env|revoke-sessions`,
`audit tail|verify`, `invite create|list|revoke`, `api <METHOD> /api/...`.

Invariants worth knowing (`Services/NodeAdmin/AGENTS.md` §invariants): no one grants or creates a role holding more than they hold;
the last owner-capable admin cannot be removed; no self suspend, revoke or MFA reset; five wrong TOTP codes lock the admin
(15 min, doubling, cap 24 h); only root receives a re-enrollment token.

## Built-in roles and permissions

Generated from `Core/NodeAdminPermissions.cs:55-62` (roles) and `:43` (`Reads` = every `.read` except `custody.wallets.read`).
`ai-operator` is a deployment-specific account, not a role: it holds the union of `operations` and `custody-operator`.

| Permission | node-owner | governance | compliance | operations | auditor | custody-operator | ai-operator | root |
|---|---|---|---|---|---|---|---|---|
| `admins.read` | x | x |  | x | x |  | x | x |
| `admins.manage` | x |  |  |  |  |  |  | x |
| `roles.read` | x | x |  | x | x |  | x | x |
| `roles.manage` | x |  |  |  |  |  |  | x |
| `audit.read` | x | x | x | x | x | x | x | x |
| `governance.read` | x | x |  | x | x |  | x |  |
| `governance.write` | x | x |  |  |  |  |  |  |
| `kyc.read` | x | x | x | x | x |  | x |  |
| `kyc.decide` | x |  | x |  |  |  |  |  |
| `kyc.configure` | x |  | x |  |  |  |  |  |
| `users.read` | x | x | x | x | x |  | x |  |
| `users.roles.assign` | x |  |  |  |  |  |  |  |
| `tenants.keys.mint` | x |  |  |  |  |  |  |  |
| `money.read` | x | x |  | x | x |  | x |  |
| `money.operate` | x |  |  | x |  |  | x |  |
| `platform.genesis` | x |  |  |  |  |  |  |  |
| `recovery.operate` | x |  |  | x |  |  | x |  |
| `keys.rotate` | x |  |  |  |  |  |  |  |
| `catalog.manage` | x |  |  |  |  |  |  |  |
| `invites.manage` | x | x |  | x |  |  | x |  |
| `custody.wallets.read` | x |  |  |  |  | x | x |  |
| `custody.wallets.create` | x |  |  |  |  | x | x |  |
| `custody.wallets.manage` | x |  |  |  |  | x | x |  |


Counts: node-owner 23, operations 10, governance 9, auditor 7, compliance 5, custody-operator 4, root 5, ai-operator 13.

What the sensitive permissions unlock (route map `Services/NodeAdmin/NodeAdminRoutePermissions.cs`):

| Permission | Unlocks (examples) | Line |
|---|---|---|
| `money.operate` | fiat payout advance/return/recover/resolve/park/restart, reversal recover/settle/resolve/clear-flag, fiat event replay, on-ramp intent resume/refund, project-treasury resolve/close | `:97-130` |
| `recovery.operate` | action/deployment/blockchain-op/DEX/saga/hosted-session recovery, wallet-identity binding clear, webhook event retry; its GET routes also require a recent login | `:144-183` |
| `kyc.decide` | KYC and AML decisions, operator attestations, **verified invitations**, revoking an invite attestation | `:56-71`, `Services/PlatformInvitations/AGENTS.md` §permissions |
| `admins.manage` | create/suspend/revoke/activate admins; **node-admin invitations** | `Services/NodeAdmin/AGENTS.md` §invariants |
| `tenants.keys.mint` | `POST /api/apikey/tenant` (tenant API keys) | `:81` |
| `catalog.manage` | OIDC client register/retire/list, holon types, webhook registration | `:84-95` |
| `keys.rotate` | wallet key rotation, OIDC signing-key rotation | `:82-83` |
| `invites.manage` | create/list/revoke unverified invitations; reads also need it (no `invites.read`) | `:62-66` |
| `custody.wallets.*` | `/api/operator/custody/*` | `:194-199` |
| `platform.genesis`, `governance.write` | genesis and governance parameters | `Core/NodeAdminPermissions.cs:12`, `:21` |

## Platform user roles (members)

Dapp roles (`Core/AzoaDappRoles.cs:5-7`): `dapp:user` (default), `dapp:developer`, `dapp:manager`. `operator:admin` is never a dapp
role (`:31-36`). Assigned by `PUT api/user/{id}/dapp-role`, which needs `users.roles.assign` for a node admin (`NodeAdminRoutePermissions.cs:77`).
A verified `dapp-builder` invitation grants `dapp:developer` (`Services/PlatformInvitations/AGENTS.md` §email-binding).

## Tenant roles

Memberships carry explicit `owner` / `finance_approver` / `member`; no role implies another. Policies exist, but no endpoint uses
them yet and assigning roles is deferred (`Services/Oidc/AGENTS.md` §tenant-roles). Tenant API keys, scope `tenant:provision`, are
minted by `tenants.keys.mint` (node-owner) and are the only way a tenant acts. See `docs/TENANT-CUSTODIAL-ONBOARDING.md`.

## Who can initiate money

An operator principal administers and recovers financial events; it does not start them. Allocation, exchange, swap, checkout and
payout initiation need a member session or a tenant API key (as stated by the owner; consistent with the route map, where operator
routes are recovery/resolve/replay and the only key-minting route is `tenants.keys.mint`).

## As observed on 2026-12-05

NodeAdmin root was being bootstrapped with two named accounts: `owner` (`node-owner`) and `ai-operator` (`operations` +
`custody-operator`). The `ai-operator` keeps its key and TOTP seed together so it can run unattended: in practice a single factor.
Revisit before real value ([known-gaps.md](known-gaps.md)).

**Verify:** `azoa-node whoami` prints the principal and permission list; compare with the table above. A `compliance` admin gets 403
`PERMISSION_DENIED` on `PUT /api/node-governance/fee-schedule` (`docs/NODE-HOST.md:906-908`).
