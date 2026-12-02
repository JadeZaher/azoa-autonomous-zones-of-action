---
type: doc
scope: Services/DeveloperAccess
---

# Services/DeveloperAccess - self-serve developer access (API keys)

A member who wants to create API keys asks for developer access; an operator approves, or a test-posture node approves at once.
Approval grants exactly the existing `dapp:developer` role, which is what `POST /api/apikey` already keys on (and what unlocks the
`dapp:develop` key scope). There is no parallel permission.

## What approval grants, and what it does not

`GrantDeveloperRoleAsync` only raises a plain `dapp:user` to `dapp:developer` (`IUserStore.TryAssignDappRoleAsync`, compare-and-set on
the observed role). It never downgrades a developer or manager, never touches the reserved node-operator identity, and never mints
`operator:admin` or `tenant:provision` (the operator route for tenant keys is separate and untouched). The developer role itself also
admits the other `DappDevelop` surfaces (holons, dApp series, fungible creation), exactly as an operator-assigned developer always has.

`ApiKeyController` create needs that role as STORED right now (never the role claim on the token: a token outlives a demotion, and an
approval is not on a token signed earlier). Without it: 403 `DEVELOPER_ACCESS_REQUIRED`, and `GET /api/apikey/scopes` answers an empty
list with that code. A member who already holds a key but lost the role may still rotate THAT key (same scopes, no widening), and
list, revoke and delete their own keys, so nobody is stranded. Approval refuses an inactive account.

## State

`developer_access_request`: one row per member, keyed by the user id N-format, so two open requests are impossible by key. Status
`pending | approved | declined`. A later request replaces a declined (or approved-then-revoked) row under a version check
(`TryOpenAsync`). `developer_access_audit` is append-only: request, approve, decline and every refusal, with the actor
(`legacy-operator`, `admin:<id>`, `root:<fingerprint>`, `auto:test-posture`, or the member). Each state change and its audit row
commit in one transaction (the same shape as `Services/OperatorAttestation`).

## Flow

- Member: `GET api/developer-access` (state and latest request), `POST api/developer-access/requests { purpose }` (1-500 chars,
  no control characters). First-party login only (`FirstPartyLogin`); limiter `developer-access` (`DeveloperAccess:RequestsPerHour`).
- Refusals: already a developer (409), request open (409), declined and inside the cooldown (429, with `retryAfter` on the status view).
- Operator: `GET api/operator/developer-access?status=`, `POST api/operator/developer-access/{userId}/decision { approve, reason }`
  (decline needs a 1-500 character reason that the member sees). Node admins need `users.read` / `users.roles.assign`.
- Re-approving an approved row re-applies the idempotent role grant, which heals a grant that failed after the decision committed.

## Settings

| Key | Default | Meaning |
|---|---|---|
| `DeveloperAccess:AutoApprove` | `false` | approve at once, but only while `OperatorAttestationPosture` says test posture |
| `DeveloperAccess:DeclineCooldownHours` | 24 | wait before a declined member may ask again (0 to 720) |
| `DeveloperAccess:RequestsPerHour` | 10 | per-member limiter budget |

Auto-approval re-evaluates the posture per request; an unreadable posture is not a test posture, so it queues for an operator.

## Deferred

- Author-level block (an operator barring one member from publishing or requesting access) is not built; only per-workflow takedown exists.
- No operator UI row yet: the operator console has no screen for this queue, only the routes above.
- No notification to the member on a decision; the Developer access page reads the state.
- A revoked developer who re-requests is queued like anyone else; there is no "reinstate" shortcut.
