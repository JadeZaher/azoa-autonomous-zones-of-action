# azoa-node-mcp

A stdio MCP server that lets an AI operate an AZOA node **as one named node-admin service account** (for example `ai-operator`, roles `operations` + `custody-operator`). It logs in the way the `azoa-node` CLI does (Ed25519 challenge signature plus TOTP), keeps the session fresh, and exposes a small set of typed tools. Design notes: [AGENTS.md](AGENTS.md). Operator background: `docs/NODE-HOST.md` §8.12.

## Configuration (environment only)

| Variable | Meaning |
|---|---|
| `AZOA_NODE_URL` | Node API origin, e.g. `https://api.azoa.ardanova.com` (no path). **https only**; plain http is accepted solely for localhost/127.0.0.1/::1 together with `AZOA_ALLOW_INSECURE=1`. Pinned as the login audience. |
| `AZOA_NODE_ADMIN_KEY_FILE` | Path to the admin key in the CLI's key-file format. |
| `AZOA_NODE_ADMIN_TOTP_FILE` or `AZOA_NODE_ADMIN_TOTP_SECRET` | The TOTP seed: bare base32, an `otpauth://` URI, or JSON with `totpSecretBase32`. |
| `AZOA_KEY_PASSPHRASE` | Only if the key is passphrase-protected (the `ai-operator` key is not). This server reads it from the environment itself. The CLI differs: `azoa-node login` reads the key passphrase only from stdin, and `AZOA_KEY_PASSPHRASE` works there only when creating keys. |
| `AZOA_NODE_ADMIN_USERNAME` | Optional label for `whoami`. |
| `AZOA_NODE_MCP_LOG` | Local activity log (default: `azoa-node-mcp.activity.jsonl` in the key file's directory). |
| `AZOA_NODE_MCP_ALLOW_ADMIN_INVITES` | `1` lets `invitation_create` make `node-admin` invitations (default off). |
| `AZOA_ALLOW_INSECURE` | `1` with a loopback http URL, for local testing only. |

See [.env.example](.env.example). Credential files live outside the repo. For `ai-operator` on the owner's machine: key `C:\Users\<you>\.azoa-keys\node\home\keys\ai-operator.key` (CLI key-file format, no passphrase) and TOTP seed `C:\Users\<you>\.azoa-keys\node\ai-operator.totp` (Drive: `AZOA release keys/home-keys-ai-operator.key`, `ai-operator.totp`). The server refuses symlinked credential files and warns once on stderr when they are readable by other users. On Windows it inspects `icacls` and skips silently if that fails, so the user-profile ACLs, not mode bits, are what protect the key, the seed and the activity log.

## Build and register

```bash
cd tools/azoa-node-mcp
npm install && npm run build        # dist/index.js is self-contained (bundles the CLI modules it uses)

claude mcp add azoa-node --scope user \
  --env AZOA_NODE_URL=https://api.azoa.ardanova.com \
  --env AZOA_NODE_ADMIN_KEY_FILE=C:\\Users\\you\\.azoa-keys\\node\\home\\keys\\ai-operator.key \
  --env AZOA_NODE_ADMIN_TOTP_FILE=C:\\Users\\you\\.azoa-keys\\node\\ai-operator.totp \
  -- node <abs path>/tools/azoa-node-mcp/dist/index.js
```

Requires Node 24 or newer.

## Tools

| Tool | Kind | What it does |
|---|---|---|
| `whoami` | read | Admin id, username, roles, permissions, node URL, session age. |
| `node_status` | read | Health, custody status, registration mode (each section independent). |
| `custody_wallets_list` | read | System custodial wallets. |
| `custody_wallet_create` / `_update` / `_archive` / `_transfer_custodian` | write | Manage system custodial wallets (no signing, no spending). |
| `invitations_list` | read | Platform invitations, optional status filter. |
| `invitation_create` | write | Creates an invitation and returns the **one-time `inviteUrl`** (sensitive). |
| `invitation_revoke` | write | Revokes an invitation. |
| `money_read` | read | `money.read` GET routes by resource (fiat events/payouts/reversals, on-ramp lots, treasuries, platform token). |
| `money_recover` | write | Operator recovery actions. Refused locally unless `confirm: true` and a `reason`. |
| `platform_genesis_status` | read | One platform genesis operation: state, version, quote, payer, ids (`money.read`). |
| `platform_genesis_authorize_accept` | write | One call: fresh authority, fresh quote, accepted only within your fee/minimum-balance caps and payer. Never signs. Refusals: `STALE_OPERATOR_SESSION`, `QUOTE_OVER_CAP`, `PAYER_MISMATCH`, `VERSION_CHANGED`. |
| `platform_genesis_continue` | write | Signs and **broadcasts** the genesis transaction (irreversible on mainnet). Refused locally without `confirmIrreversible: true`. |
| `audit_tail` / `audit_verify` | read | Recent audit rows; server and local hash-chain verification. |
| `api_get` | read | Generic GET, only for routes in `src/route-allowlist.json`. |

Every write tool requires a `reason`. `money_recover`, `custody_wallet_archive`, `custody_wallet_transfer_custodian`, `invitation_revoke` and `invitation_create` (for `node-admin` or `verified: true`) also need `confirm: true` and are refused locally otherwise. `node-admin` invitations are off unless `AZOA_NODE_MCP_ALLOW_ADMIN_INVITES=1`, and never for `node-owner`. Errors come back as `{error: {code, message, hint?}}` with the node's code and message verbatim.

## Security model

- Acts only as the one named admin whose key and seed it holds. **Permissions are fixed server-side** by that admin's roles; the server cannot widen them.
- Deny by default: no generic write tool. `api_get` accepts only GET routes present in an allow-list generated from `Services/NodeAdmin/NodeAdminRoutePermissions.cs` (`npm run generate:allowlist`; a test fails when the two drift). Routes that return secrets (webhook registration) are excluded.
- Two audit trails: the node's hash-chained audit (`admin:<id>`) and a local JSONL activity log (time, tool, action, target id, reason, HTTP status; never request bodies, tokens or keys).
- Key, seed, TOTP codes and session tokens never appear in results, logs or protocol output (a scrubber backs this up; tests scan for the known secrets).
- **Key plus TOTP seed on one machine make this account single-factor.** That is acceptable for a testnet-scale service account; revisit it (hardware-held key, approval step for `money_recover`, or a separate co-signer) before real value flows through it.

## Develop

```bash
npm run typecheck && npm test       # tests run a fake node with real Ed25519 + TOTP; the smoke test needs `npm run build` first
```
