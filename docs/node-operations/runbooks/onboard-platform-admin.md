---
type: runbook
scope: docs/node-operations
---

# Onboard a platform admin

Who: a caller with `admins.manage` that holds every permission the new role grants (root always may). For an AI account, the **owner** runs this. Source:
`docs/NODE-HOST.md` section 8.12, `tools/azoa-node-cli/README.md` Bootstrap walkthrough.

Pick the role first: `node-owner`, `governance`, `compliance`, `operations`, `auditor`, `custody-operator` ([identities-and-roles.md](../identities-and-roles.md)). Least privilege: the smallest set that does the job.

**Path A: direct creation**

1. Creator logs in: `azoa-node login --profile <creator>` (or `--root`).
2. `azoa-node admins create --username <name> --display-name "<Name>" --role <roleId> --profile <creator>`. The one-time enrollment token (valid up to 4 h) prints once; deliver it out of band.
3. The new admin, on **their own machine**, runs `azoa-node enroll --origin https://api.azoa.ardanova.com --profile-name <name>`, pastes the token at the hidden prompt, adds the QR code to an authenticator app.
   For an unattended service account the key and TOTP seed will sit together, which is single-factor in practice (see [known-gaps.md](../known-gaps.md)).
4. The admin reads out the key fingerprint over a separate channel. The creator (or any dominating admin) runs
   `azoa-node admins activate <adminId> --fingerprint <fp> --profile <creator>`.
5. The new admin logs in: `azoa-node login --profile <name>`.

**Path B: invitation.** `azoa-node invite create --kind node-admin --role <roleId>` (needs `invites.manage` and `admins.manage`; role not `node-owner`, not above the inviter). The invitee accepts the link, completes enrollment, and still needs step 4.

For a custody-only account use [create-custody-operator.md](create-custody-operator.md).

**Verify:** `azoa-node admins show <adminId>` shows status active and the intended role; `azoa-node whoami --profile <name>` lists exactly the table's permissions; a permission it should not have (for example `PUT /api/node-governance/fee-schedule` as compliance) returns 403 `PERMISSION_DENIED`; the audit tail shows `admin.*` rows for the creation and activation.
