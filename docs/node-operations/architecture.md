---
type: doc
scope: docs/node-operations
---

# Architecture

## Services (Railway project `ardanova`, one environment `production`, as observed on 2026-12-05)

| Service | What | Source today | Health |
|---|---|---|---|
| `azoa-api` | .NET 10 WebAPI (`Dockerfile`, entrypoint `docker-entrypoint.sh`) | GitHub `main`, Dockerfile build | `GET /health` |
| `azoa-schema` | One-shot job: applies schema, provisions the runtime DB user, exits | GitHub `main`, same Dockerfile, start arg `schema` | terminal `SUCCESS` |
| `azoa-frontend` | Next.js site, operator console under `/operator`, public `/invite`, `/oidc/*` | GitHub `main`, Dockerfile build | `GET /api/health` |
| SurrealDB | Only data store | image `surrealdb/surrealdb:v3` (floating tag) | `/health`, private |

Schema job: `docker-entrypoint.sh:149-155` (`schema` branch: wait for DB, `surrealforge up`, provision the runtime user, exit).
The runtime user is a database-level `EDITOR` (`docker-entrypoint.sh:130`); the API never holds owner credentials.
The frontend health route calls the API's `/health` with a 3 s timeout and answers 503 if it fails
(`frontend/src/app/api/health/route.ts:10-40`), so a green frontend implies a reachable API.

`/health` aggregates four checks: storage, `kyc-schema`, provider monitor, real-value readiness
(`Observability/HealthCheckExtensions.cs:21-36`). `kyc-schema` fails until the schema the build needs exists, which keeps
an API built ahead of its schema from serving (`Services/Kyc/AGENTS.md` §deploy-order).

## Diagram

```mermaid
flowchart LR
  subgraph Browser
    U[Member / invitee]
    OP[Operator console user]
    APP[Mobile authenticator]
  end
  subgraph CLI side
    CLI[azoa-node CLI / MCP]
  end
  subgraph Railway production
    FE[azoa-frontend<br/>azoa.ardanova.com]
    API[azoa-api<br/>api.azoa.ardanova.com]
    SCH[azoa-schema job]
    DB[(SurrealDB)]
  end
  EXT[Identomat / Stripe test / Algorand testnet]
  U --> FE
  OP --> FE
  FE -- server-side BFF, API_URL --> API
  APP -- OIDC + API --> API
  CLI -- Ed25519 + TOTP, /api/node-admin --> API
  API --> DB
  SCH --> DB
  API --> EXT
```

## Trust boundaries

| Boundary | Rule | Source |
|---|---|---|
| Browser to API | The site does not proxy `/api`; the operator console uses a same-origin Next route that holds the operator token in an HttpOnly cookie scoped to `/api/operator` | `frontend/src/app/operator/AGENTS.md` §Trust boundary |
| Node admin vs user | Separate tables, token kind (`token_use=node_admin`) and controllers; a node-admin token works only on mapped operator routes and `api/node-admin/*` | `Services/NodeAdmin/AGENTS.md` intro, §token-validation |
| OIDC vs API | OIDC tokens (ES256) are refused on API routes; login JWTs (HS256 on `Jwt:Key`) cannot pass the OIDC validator | `Services/Oidc/AGENTS.md` §token-separation |
| API vs schema authority | Schema owner credentials exist only in `azoa-schema`; the API is designed to run with `AZOA_SKIP_MIGRATIONS=1` and a database-scoped user (live value unverified) | `docker-entrypoint.sh:158-171`, `deploy/railway/DEPLOY.md:188-195` |
| Audit | `node_admin_audit` is hash-chained and append-only; it detects edits, it does not stop a database root from rewriting the chain | `Services/NodeAdmin/AGENTS.md` §audit (Honest scope) |

## Identities (summary; detail in [identities-and-roles.md](identities-and-roles.md))

Legacy operator (password, web console) · break-glass root (Ed25519, people-management only) · named node admins (key + TOTP + role) ·
platform users (members, dapp roles) · tenants (API keys) · OIDC relying parties.

## Environment name matters

The API runs as `ASPNETCORE_ENVIRONMENT=Staging` (observed). Several guards test `IsProduction()` and are therefore
inert on this node, and `appsettings.Production.json` is not loaded. See [configuration.md](configuration.md#environment-staging-vs-production).

**Verify:** `curl -s -o /dev/null -w '%{http_code}\n' https://api.azoa.ardanova.com/health` returns `200`, and
`https://azoa.ardanova.com/api/health` returns `200` with `"status":"ready"`.
