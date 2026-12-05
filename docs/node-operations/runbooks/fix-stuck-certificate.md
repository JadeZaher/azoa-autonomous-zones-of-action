---
type: runbook
scope: docs/node-operations
---

# Fix a stuck custom-domain certificate

Symptom: a Railway custom domain stays in "waiting for certificate" or HTTPS fails for days (the API domain was stuck 16 days, as observed 2026-12-05).
Who: owner (or AI with explicit confirm-first approval; DNS and domain changes are confirm-first).

1. Check state: Railway dashboard (service > Settings > Networking), or MCP `domain-status` / `list-domains`. Confirm Cloudflare: the CNAME is **DNS-only** (grey cloud) and the `_railway-verify` TXT exists.
2. Try once: MCP `retry-domain-certificate` (unverified that it helps in this case). Do not wait more than a day.
3. **Delete the domain in Railway and add it again** (dashboard, or MCP `delete-domain` then re-add; the re-add step through MCP is unverified). Railway issues a **new CNAME target and verify record**.
4. In Cloudflare, replace the CNAME target and the TXT value with the new ones; keep the CNAME DNS-only.
5. Wait for Railway to show the domain active.
6. Re-check everything bound to the hostname ([domains-and-certificates.md](../domains-and-certificates.md)): `Oidc__Issuer`, `NodeAdmin__Audience`, CLI profile origin.

**Verify:** `curl -sS -o /dev/null -w '%{http_code} %{ssl_verify_result}\n' https://api.azoa.ardanova.com/health` prints `200 0`; `azoa-node whoami` works; `/.well-known/openid-configuration` returns the expected issuer.
