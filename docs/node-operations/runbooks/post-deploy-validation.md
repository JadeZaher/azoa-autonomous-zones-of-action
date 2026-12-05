---
type: runbook
scope: docs/node-operations
---

# Post-deploy validation checklist

Run after every merge to `main`, variable change, or domain change. Use the **real** environment: each lane passed stand-ins, and the public `/invite` page still shipped without the site's
runtime configuration; only a live browser run caught it. Autonomous for AI operators.

1. **Deployments.** `azoa-schema`, `azoa-api`, `azoa-frontend` latest deployments are `SUCCESS` and carry the merge commit SHA. Schema reached `SUCCESS` before you trust the API ([deploy-and-rollback.md](../deploy-and-rollback.md)).
2. **API health.** `curl -s https://api.azoa.ardanova.com/health` is `200`; all of `storage-db`, `kyc-schema`, `provider-monitor`, `real-value-configuration` healthy.
3. **Site health.** `curl -s https://azoa.ardanova.com/api/health` shows `"status":"ready"`.
4. **Certificate.** `curl -sSI https://api.azoa.ardanova.com/health` has no TLS error.
5. **Admin login and audit.** `azoa-node login --profile <p>`, `azoa-node whoami` (principal and permissions match [identities-and-roles.md](../identities-and-roles.md)), `azoa-node audit verify` exits `0`.
6. **Posture unchanged.** The variables in the posture list ([simulation-and-test-postures.md](../simulation-and-test-postures.md)) are as expected (names and non-secret values only).
7. **Registration still closed.** `POST /api/user/register` without an invitation returns 403 `INVITATION_REQUIRED`.
8. **Browser run (live).** In a real browser: `https://azoa.ardanova.com/invite#<token>` (an unverified test invitation named `zz-...`) renders and previews; `/operator/login` loads; `/operator/invitations` and `/operator/custody` render for the legacy operator (owner).
9. **OIDC and App Links.** `/.well-known/openid-configuration` issuer matches; `https://azoa.ardanova.com/.well-known/assetlinks.json` is `200`, `application/json`, no redirect.
10. **Custody.** `azoa-node api GET /api/operator/custody/status` available (custody-operator or owner).
11. **Record.** Add the result to the local activity log; if any step fails, follow the stop conditions in [ai-operator-governance.md](../ai-operator-governance.md) and consider rollback.

Any new feature adds its own live check to this list in the same PR.

**Verify:** all eleven pass; the audit tail shows only your own expected rows since the deploy.
