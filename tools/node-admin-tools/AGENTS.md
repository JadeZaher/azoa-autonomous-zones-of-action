---
type: directory-doc
---

# tools/node-admin-tools: shared node-admin tool manifest

`manifest.json` is the ONLY source of tool name, description, input schema, required permission and class. Consumers: the stdio server (`../azoa-node-mcp/src/tools.ts`, handlers stay in TS) and, from P3, the remote `/mcp/node` endpoint (C#). `manifest.schema.json` is its JSON Schema (draft-07).

## Entry fields

- `permission`: permission the effective scope must hold for the tool to be listed and called. Null only for `whoami` (self-introspection, `/api/node-admin/me` needs none) and `api_get` (`permissionFromRoute`: the matched route's permission applies). A tool whose `routes[]` carry a stricter permission (`money_recover` dex-settle-review needs `recovery.operate`) requires BOTH at call time.
- `extraPermissions`: conditional additions (`invitation_create` kind=node-admin also needs `admins.manage`, OD-4).
- `class`: read | write | consequential | irreversible. `classOverrides` raise it per argument (`invitation_create` node-admin or verified is consequential). Write and above need `reason`; consequential and irreversible need `confirmArgument` and (remote) a ticket. `remoteAddsConfirm` marks a ticketed tool whose stdio schema has no confirm argument (`platform_genesis_authorize_accept`): the remote layer adds `confirm`, stdio is unchanged.
- `routes`: every node route the tool can reach. `source: route-map` rows get `permission`/`recent` from `Services/NodeAdmin/NodeAdminRoutePermissions.cs` via `npm run sync:manifest` (in `tools/azoa-node-mcp`); `node-admin-controller` rows are `/api/node-admin/*` controller policies (checked against the controller source); `public` rows need no permission.
- `extraChecks` / `pickListOverrides`: remote-only declarative rules. `invitation_create` kind=node-admin must pass `roleWithinEffectiveScope` on `nodeAdminRole` (OD-4) and returns the pick-list without `inviteUrl`. Conditions are `{argument, equals}` or `{argument, present: true}`; `custody_wallet_update` becomes consequential when `purpose` is present. stdio ignores these (behaviour unchanged).
- `api_get.deniedPathPatterns` is the single source of deny patterns: `azoa-node-mcp/src/allowlist.ts` reads it and also drops every route whose permission is in `neverGrantablePermissions` (so stdio no longer reaches `GET api/admin/oidc/clients`).
- `serverStateVersion`: what a ticket binds as server state, always the target row's revision (R4), never a node-wide counter.
- `pickList` / `responseShape`: `picked` tools return exactly `pickList`; `composed` tools build their own object; `passthrough` tools (`money_read`, `money_recover`, `api_get`) return the node body as-is on stdio. A remote pick-list for them is a P3 prerequisite (see Deferred).
- `neverGrantablePermissions`: `keys.rotate`, `catalog.manage`. No tool or route may carry them; root and node-owner administration (`/api/node-admin/admins|roles|root`) has no entry.

## Drift guards (`../azoa-node-mcp/test/manifest.test.ts`)

Schema validity; every route-map route equals the C# map (run `npm run sync:manifest` after changing it); `/api/node-admin/*` and public routes match their controller source; every tool has a known permission; class, confirm, ticket and annotation rules; no entry for never-grantable, root, owner or webhook-secret reads; stdio tool list equals the manifest.

## Deferred

Remote pick-lists for the passthrough tools; the C# consumer of this file (P3); `platform_genesis_authorize_accept` and `platform_genesis_continue` are superseded by `platform_genesis_preview` + `platform_genesis_confirm` (single confirm, Services/Fungible/AGENTS.md §genesis-single-confirm) and stay only until the server endpoints are removed. `whoami` has no scope: P3 must decide whether it is always listed.
