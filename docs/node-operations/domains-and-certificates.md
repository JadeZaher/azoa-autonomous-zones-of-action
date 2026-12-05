---
type: doc
scope: docs/node-operations
---

# Domains and certificates

As observed on 2026-12-05 (none of this is in the repo; confirm in Railway and Cloudflare):

| Name | Points to | Notes |
|---|---|---|
| `https://azoa.ardanova.com` | `azoa-frontend` | website; operator console under `/operator`; **does not proxy `/api`** |
| `https://api.azoa.ardanova.com` | `azoa-api` (Railway custom domain) | OIDC issuer; node-admin audience; CLI/MCP origin |
| `https://azoa-api-production.up.railway.app` | `azoa-api` | Railway-generated fallback |

DNS is on Cloudflare. For Railway to verify and issue a certificate for the API name, its CNAME must be **DNS-only** (not proxied) and a
`_railway-verify` TXT record must exist. The CNAME **target is issued by Railway per domain**: re-adding a domain changes it.

## Things that bind to the API origin

Changing the API hostname is not a DNS-only change. These must move with it:

- `Oidc__Issuer` (every issued token and discovery document carry it; relying parties pin it).
- `NodeAdmin__Audience` (every admin login signs it; the CLI pins it in the profile origin and refuses a mismatch) (`tools/azoa-node-cli/README.md` Key handling).
- Redirect URIs and the App Links file, if the **site** host changes (`frontend/public/.well-known/assetlinks.json`).
- Frontend `API_URL`, `Cors__AllowedOrigins__N`, `Registration__Invitations__BaseUrl`.

## Failure seen: certificate stuck for 16 days

The API custom domain's certificate sat unissued for 16 days. It was fixed by **deleting the Railway domain and re-adding it**, which
issued a new CNAME target that had to be copied into Cloudflare. Waiting longer did not help. Procedure:
[runbooks/fix-stuck-certificate.md](runbooks/fix-stuck-certificate.md).

**Verify:** `curl -sS -o /dev/null -w '%{http_code} %{ssl_verify_result}\n' https://api.azoa.ardanova.com/health` prints `200 0`; the same for the site's `/api/health`;
`nslookup -type=TXT _railway-verify.api.azoa.ardanova.com` returns the Railway record.
