---
type: runbook
scope: docs/node-operations
---

# Create a system custodial wallet

Who: `custody.wallets.create` (custody-operator, node-owner, or the legacy operator via the console at `/operator/custody`).
AI operators: testnet only, label prefixed `zz-` unless the owner named it ([ai-operator-governance.md](../ai-operator-governance.md)).

1. `azoa-node login --profile <profile>` (recent login required for writes).
2. Check custody: `azoa-node api GET /api/operator/custody/status --profile <profile>`. If it says unavailable, **stop**: a create would return `409 CUSTODY_DISABLED` and generate nothing.
3. Create (body `SystemCustodialWalletCreateRequest(chain, label, purpose)`, `Services/Custody/SystemCustodialWalletService.cs:27`):
   `azoa-node api POST /api/operator/custody/wallets --data '{"chain":"Algorand","label":"zz-<name>","purpose":"<why>"}' --profile <profile>`
   (the accepted `chain` values and any default are unverified; the MCP server, when available, wraps this call.)
4. Note the returned wallet id and address. Fund it from outside AZOA with testnet ALGO if needed. There is no spend path from a system wallet.
5. Rename: `PATCH /api/operator/custody/wallets/{id}` with `{"label":"..."}`. Archive: `POST .../{id}/archive` (read-only afterwards, key retained). Transfer custody: `POST .../{id}/transfer-custodian` with `{"toAdminId":"..."}` (target must hold `custody.wallets.manage`).

**Verify:** `GET /api/operator/custody/wallets` lists the wallet as `active` with the address; the audit tail shows an `intent` row then `ok` with target `system_wallet:<id>` and your admin id.
