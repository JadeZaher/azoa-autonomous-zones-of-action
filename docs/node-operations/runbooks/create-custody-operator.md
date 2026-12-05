---
type: runbook
scope: docs/node-operations
---

# Create a custody operator

A custody operator is a named admin whose only role is `custody-operator` (`audit.read`, `custody.wallets.read/create/manage`). The CLI refuses any other role here,
so this command can never mint a `node-owner` (`tools/azoa-node-cli/README.md` command table).

Who: `admins.manage`, and the caller must hold all four permissions of the role (root always may; owner does).

1. `azoa-node login --profile <creator>`.
2. `azoa-node operator create --username <name> --display-name "<Name>" --role custody-operator --profile <creator>`. Token prints once.
3. The new operator enrolls on their own machine: `azoa-node enroll --origin https://api.azoa.ardanova.com --profile-name <name>`.
4. Activate with the fingerprint read out over another channel: `azoa-node admins activate <adminId> --fingerprint <fp> --profile <creator>`.
5. Prerequisite for creating wallets: custody must be available, `CustodialAccounts__CustodyMode=Platform` and a wallet encryption key set ([custody.md](../custody.md)).

**Verify:** `azoa-node whoami --profile <name>` shows exactly the four permissions; `azoa-node api GET /api/operator/custody/status --profile <name>` returns available; the same account gets 403 on a money or KYC route.
