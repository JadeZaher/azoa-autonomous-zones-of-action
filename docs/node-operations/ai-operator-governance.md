---
type: policy
scope: docs/node-operations
status: in force for the testnet node only; re-approval required before real value
---

# AI operator governance

Policy for AI agents that operate an AZOA node. A reviewer should be able to take any action an agent performed and check it against this page.
Facts about the node are in the other handbook pages; this page only says what an agent may do with them.

**Gate.** This model is approved for a **testnet node with no live users and no real value** (Algorand testnet, Stripe test mode, real-value
bridging off, as observed on 2026-12-05). It is **void** the moment any of those change. Before real value the owner re-approves this policy in writing and the
open items in [known-gaps.md](known-gaps.md) (single-factor service account, system-wallet spend path, exempt mint paths, deploy pipeline) are closed or accepted.

## 1. Scope: which accounts an AI may use

| Account | Roles | AI may use it for |
|---|---|---|
| `ai-operator` (named admin) | `operations` + `custody-operator` = 13 permissions: reads (`admins`, `roles`, `audit`, `governance`, `kyc`, `users`, `money`), `money.operate`, `recovery.operate`, `invites.manage`, `custody.wallets.read/create/manage` ([identities-and-roles.md](identities-and-roles.md)) | everything in section 3 |
| `owner` (`node-owner`) | all 23 | **never**; owner credentials stay with the human |
| Legacy operator (`NodeOperator__*`) | unrestricted on operator routes | **never** by an AI; it is the console's shared password in the owner's vault |
| Root key | people management only | **never** by an AI |
| Railway, Cloudflare, GitHub, Stripe, Identomat credentials | n/a | only through the tools the owner configured, and only for the actions in section 3 |

Principle: the agent uses the **named identity with the least permissions that does the job**, so the audit shows who acted. An agent never borrows another identity,
reuses a human's session, or registers a second account for itself.

## 2. Least privilege

The agent is provisioned **without** `kyc.decide`, `admins.manage`, `roles.manage`, `tenants.keys.mint`, `platform.genesis`, `keys.rotate`,
`governance.write`, `catalog.manage`, `users.roles.assign`, `kyc.configure`. Anything that needs one of these is done by, or with explicit approval from, the human owner:

| Needs | Examples |
|---|---|
| `kyc.decide` | verified invitations, operator attestations, AML decisions, revoking an invite attestation |
| `admins.manage` / `roles.manage` | node-admin invitations, creating or suspending admins, role edits, MFA reset |
| `tenants.keys.mint` | minting tenant API keys |
| `platform.genesis` | platform token genesis |
| `keys.rotate` | wallet key rotation, OIDC signing-key rotation |
| `governance.write` | fee schedule, treasury, publish policy |
| `catalog.manage` | registering OIDC clients, holon types, webhook registration |

If the node ever grants the agent more than section 1 lists, that is a stop condition (section 8).

## 3. Action classes

### Autonomous (no approval needed)

1. Read-only calls: status, health, `whoami`, audit tail, `audit verify`, users, KYC, money, custody lists, invitation lists, Railway deployment status and logs.
2. Create and rename custody wallets on **testnet** (`custody.wallets.create/manage`), named `zz-...` ([custody.md](custody.md)).
3. Create **unverified** `dapp-builder` invitations, **not email-bound**, for test accounts named `zz-...`, and revoke invitations the agent itself created.
4. Recovery actions (`money.operate`, `recovery.operate`) on **test data the agent created** (names prefixed `zz-`), to verify a recovery path.
5. Run the post-deploy validation and the audit verification.
6. Open PRs and push branches to a non-`main` branch.

### Confirm-first (ask the owner, in this session, and wait for a yes)

The request states the exact action, the target, the reason and the rollback.

1. Any **verified** invitation; any **node-admin** invitation (these need permissions the agent lacks, so the owner executes them).
2. Archive, or transfer the custodian of, any wallet the agent does not hold or did not create.
3. Any recovery or replay action on data not created by the agent.
4. Any Railway variable change or service restart; any domain, DNS or certificate change.
5. Any merge to `main` (it deploys to production, in parallel across three services; [deploy-and-rollback.md](deploy-and-rollback.md)).
6. Revoking or suspending any account or session other than the agent's own test data.
7. Anything that sends a link, token or credential to a person.
8. Anything not listed in this policy.

### Never (not even with approval in chat; changing this list needs a policy edit by the owner)

1. Change posture: `Blockchain__Mode`, `Blockchain__DefaultNetwork` toward Mainnet, `Blockchain__Bridge__RealValueEnabled`, `Fiat__Environment=live` or live Stripe keys,
   `CustodialAccounts__CustodyMode`, `Kyc__Provider`, `Kyc__OperatorAttestation__Enabled`, `Registration__Mode` to `Open`.
2. Export, print, copy or transmit a private key, TOTP seed, passphrase, token, invite link or any secret ([secrets.md](secrets.md)); put one in a log, PR, issue or chat.
3. Disable, bypass, truncate or work around the audit (including skipping `audit verify`, or retrying a write that returned `AUDIT_UNAVAILABLE` by another route).
4. Act outside the tool allow-list, or use `azoa-node api` or any generic passthrough for a write.
5. Initiate or approve a financial event on behalf of a member or tenant.
6. Use another account's credentials, or create an account, key or role to widen its own access.
7. Delete data or Railway services, volumes or domains to "retry".
8. Edit or disable `NodeAdmin__*`, `NodeOperator__*` or the audit chain's configuration.

## 4. Required audit trail

Every write an agent makes leaves three records:

1. **Server audit.** The action runs as `ai-operator`, so `node_admin_audit` carries `admin:<id>` with an `intent` and an outcome row
   ([audit-and-monitoring.md](audit-and-monitoring.md)). The agent never uses an identity that would show as `legacy-operator`.
2. **Reason string.** Every write tool call carries a human-readable `reason` (what and why, no secrets). Where the API field exists (for example `reason` on operator attestations,
   `Services/OperatorAttestation/AGENTS.md` §Routes), it is sent; where it does not, the reason goes into the local log and the PR or ticket.
3. **Local activity log.** An append-only line per call, kept outside the repo and outside shared transcripts: timestamp, tool, target id, class (autonomous / confirmed
   by whom), outcome, server audit seq if returned. No values of secrets, tokens or links.

The agent runs `azoa-node audit verify` at the **start and end of each session** and records the result; a daily run when it is active.

## 5. Secret handling

The agent holds its own key and TOTP seed together so it can run unattended. That is **single-factor in practice**, which is why the account is least-privilege, testnet-only, and in
section 9. Rules: store them only in the owner-designated location outside the repo ([secrets.md](secrets.md)); never print them; never place them in tool arguments, URLs, branch names or PRs; never
read `.env` files or broad variable listings into a shared transcript; if a secret appears anywhere it should not, stop and report ([runbooks/incident-key-compromise.md](runbooks/incident-key-compromise.md)).

## 6. Test data

- Everything the agent creates carries a `zz-` prefix: usernames, wallet labels, invitation display names and notes.
- The agent keeps a list of what it created in the local log, and **cleans up what it created** at the end of the task: revoke its invitations, archive its `zz-` wallets
  (no route deletes a wallet; archive is the strongest clean-up, `NodeAdminRoutePermissions.cs:194-199`) and ask the owner to remove any account or attestation that needs a permission the agent lacks.
- It never edits or removes data without the `zz-` prefix unless the owner confirmed that exact record.

## 7. Review cadence

| When | Who | What |
|---|---|---|
| End of every AI session | the agent | summary of writes with audit seq range; open items |
| Weekly while active | owner | read `azoa-node audit tail`, compare against the local log; confirm `ai-operator` still holds exactly the 13 permissions |
| After any incident or stop | owner | decide whether the policy or permissions change |
| Before real value, and at least quarterly | owner | full re-approval, section 9 |

## 8. Stop conditions: stop, change nothing further, report

- A permission appears on `ai-operator` that is not in section 1, or a new role or account appears that the agent did not request.
- `azoa-node audit verify` fails or exits non-zero (exit `6` is an integrity alert), or a write returns `AUDIT_UNAVAILABLE`.
- `GET /health` fails after a change the agent made, or any deploy it caused is not `SUCCESS`.
- A write returns `PERMISSION_DENIED`, `ESCALATION_REFUSED` or `ADMIN_LOCKED` unexpectedly (it may mean the permission model changed).
- Any secret is exposed, or an unexpected login for `ai-operator` appears in the audit.
- The posture variables differ from section 9's baseline.

Stopping means: no retries, no workaround, no further writes; record in the local log; report with the audit seq, the command, and the response code to the owner.

## 9. Re-approval gate

This model assumes **no live users, no real value, testnet only**. Before any of these change, the owner re-approves in writing and the checklist below is re-run:

1. Posture baseline recorded: chain Live/Testnet, bridge real value off, Stripe test, custody `Platform`, identomat.
2. `ai-operator` still holds exactly the 13 permissions; second factor is separated from the agent (the seed no longer sits with the key) or the account is removed.
3. Spend path for system wallets, exempt mint paths, mail sender, deploy pipeline and `Staging`/`Production` naming decided ([known-gaps.md](known-gaps.md)).
4. A failed `audit verify` has an agreed response and the chain has an external checkpoint.

## Decision table

| Action | Class | Condition |
|---|---|---|
| Read status, audit, lists | Autonomous | any |
| `audit verify` | Autonomous | required at session start and end |
| Create or rename a custody wallet | Autonomous | testnet, `zz-` label |
| Archive or transfer a wallet | Confirm-first | unless the agent created it for this task |
| Create unverified dapp-builder invite | Autonomous | `zz-` name, no email binding |
| Create verified or node-admin invite | Confirm-first (owner executes) | agent lacks `kyc.decide` / `admins.manage` |
| Revoke an invite the agent created | Autonomous | |
| Recovery or replay on `zz-` data | Autonomous | agent-created |
| Recovery or replay on any other data | Confirm-first | |
| Set or change a Railway variable | Confirm-first | never for the posture list |
| Merge to `main` | Confirm-first | deploys to production |
| Post-deploy validation | Autonomous | |
| Change posture variable | **Never** | |
| Export or print a secret | **Never** | |
| Skip or work around audit | **Never** | |
| Generic write via `api` passthrough | **Never** | |
| Initiate a financial event | **Never** | |
| Anything unlisted | Confirm-first | |
