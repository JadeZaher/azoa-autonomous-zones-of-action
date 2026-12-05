---
type: doc
scope: docs/node-operations
---

# Secrets

**Names only in this repository; values never.** Anything you can read in a terminal, ticket or chat counts as exposed.

## Where things live (as observed on 2026-12-05)

| What | Where |
|---|---|
| Runtime secrets (`Email__Resend__ApiKey`, `Jwt__Key`, `AZOA__WalletEncryptionKey`, `NodeOperator__Password`, `Oidc__PairwiseSecret`, `SurrealRuntime__Password`, vendor and Stripe keys) | Railway variables on the owning service |
| Working copies of keys and credentials | outside the repo on the operator's machine, `~/.azoa-keys/` |
| Backup | the owner's private Google Drive folder "AZOA release keys" |
| Index of what is where | `SECRETS-INDEX.md` in that Drive folder (names, purpose, rotation notes; no values) |
| Node-admin signing keys and profiles | `~/.azoa/keys/<name>.key` (scrypt + AES-256-GCM envelope), `~/.azoa/config.json`, pins in `~/.azoa/audit-pins/` (`tools/azoa-node-cli/README.md` Key handling) |
| Repo | `*.env.example` files name each secret and its Drive file; they hold no values |

Note the two similarly named directories: `~/.azoa-keys/` (release secrets, owner convention) and `~/.azoa/` (the CLI's own state).

## Rules

1. Secrets reach Railway only as variables, set by the owner or with explicit approval ([ai-operator-governance.md](ai-operator-governance.md)).
2. A key passphrase goes through `AZOA_KEY_PASSPHRASE` or the prompt, never an argument. Enrollment tokens go through stdin or the hidden prompt.
3. When adding a secret: add its name to the relevant `*.env.example`, its row to `SECRETS-INDEX.md` (no value), then set it on Railway.
4. Do not paste values into pull requests, issues, chat, MCP tool arguments that are logged, or shell history. The `azoa-node` CLI never reads or prints `.env` values.
5. Do not run broad `list-variables` calls into a shared transcript; the output includes values.

## Rotation

| Secret | Effect and procedure |
|---|---|
| Legacy operator password | change `NodeOperator__Password` and `NodeOperator__CredentialRevision` (+1), redeploy once; never decrement ([runbooks/rotate-operator-password.md](runbooks/rotate-operator-password.md)) |
| `NodeAdmin__RootPublicKeys` / `__RootKeyRevision` | edit the key list, raise the revision, redeploy; every root session ends; lowering the revision disables root login (`Services/NodeAdmin/AGENTS.md` §configuration) |
| An admin key | `azoa-node keys add` (new key proves possession) then `keys revoke`; or `mfa reset` (root issues the new token) |
| `Jwt__Key` | invalidates every login token and the derived node-admin challenge key; coordinate a re-login (HS256, `Services/NodeAdmin/AGENTS.md` §threat-notes) |
| `AZOA__WalletEncryptionKey` | do not change by hand; wallet keys are re-wrapped by `POST /api/admin/key-rotation/rotate` (`keys.rotate`, `Services/Custody/AGENTS.md` §rotation) |
| `Oidc__PairwiseSecret` | rotating is a migration, not a config change (`Models/Oidc/OidcPocos.cs:140`) |
| OIDC signing keys | automatic, or `POST /api/admin/oidc/keys/rotate` |
| `Email__Resend__ApiKey` | create a new key at Resend, set it on `azoa-api` together with nothing else changed, confirm `/health` shows `email` Healthy, then delete the old key at Resend; send-only keys suffice for the node (domain management needs a full-access key) |
| Vendor / Stripe keys | rotate at the vendor, update the Railway variable, validate |

Compromise: [runbooks/incident-key-compromise.md](runbooks/incident-key-compromise.md).

**Verify:** after any rotation the post-deploy checklist passes and `azoa-node audit verify` exits `0`.
