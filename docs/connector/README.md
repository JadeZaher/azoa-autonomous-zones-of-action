---
type: doc
scope: docs/connector
---

# The AZOA MCP connector

The AZOA connector lets an AI assistant or agent you use work in AZOA **as you**: read your workflows and runs, check and publish
workflows, and start test runs. It is a remote [Model Context Protocol](https://modelcontextprotocol.io) server. You add it to your
client by URL, sign in with your AZOA account once, and approve what the client may do.

You need an AZOA account on the node. The connector creates no accounts: AZOA stays invite-only.

**URL:** `https://api.azoa.ardanova.com/mcp`

(Another AZOA node has its own URL: its API address followed by `/mcp`.)

## Add it to your client

### Claude (claude.ai and Claude Desktop)

1. Open **Settings → Connectors → Add custom connector**.
2. Name it `AZOA` and paste the URL above. Leave the OAuth client fields empty.
3. Select **Connect**. A browser tab opens on AZOA (see [Signing in](#signing-in)).
4. In a chat, enable AZOA from the tools menu.

### Claude Code

```bash
claude mcp add --transport http azoa https://api.azoa.ardanova.com/mcp
```

Then type `/mcp` in Claude Code, choose `azoa` and **Authenticate**. Claude Code opens your browser and receives the result on a
local address on your machine.

### Other clients

Any MCP client that supports Streamable HTTP with OAuth works. It needs to:

- support the MCP authorization flow (it discovers everything from the `401` the URL answers with),
- identify itself with a **Client ID Metadata Document** — an `https` URL serving JSON with `client_id` (the same URL),
  `client_name` and `redirect_uris`. AZOA does not offer open dynamic client registration.
- use PKCE (S256) and send `resource=https://api.azoa.ardanova.com/mcp` on the authorize and token requests.

Redirect URIs must be `https`, or `http://localhost` / `http://127.0.0.1` for desktop and command-line tools (any port).

The discovery documents are public:

- `https://api.azoa.ardanova.com/.well-known/oauth-protected-resource`
- `https://api.azoa.ardanova.com/.well-known/oauth-authorization-server`

## Signing in

1. AZOA asks you to sign in (skipped if you already are).
2. The next screen names the tool by the **web address its details came from** — for Claude that is `claude.ai`. The name below it
   is what the tool calls itself. If the address is not one you expect, select **Cancel**.
3. It lists what the tool will be able to do, one sentence per permission. **Run workflows for you on this test node** is unticked; tick it
   only if you want the assistant to run workflows.
4. Select **Connect**. You return to your client, connected.

## Permissions

| Scope | What it allows | When it is granted |
| --- | --- | --- |
| `mcp:read` | Read your AZOA profile and workflows, and the runs it starts. | Always. |
| `dapp:develop` | Create and publish workflows as you. | While your account has developer access (re-checked on every call). |
| `action:execute` | Run workflows for you on this test node. Anything that changes your wallets, votes, loans or data, or that signs a payment, waits for you to approve it in AZOA. | Only if you tick it, and only while the node is a test network. |
| `offline_access` | Stay connected for up to 30 days without signing in again. | If the client asks for it. |

## Tools

| Tool | Reads or changes | Scope |
| --- | --- | --- |
| `whoami` | reads | `mcp:read` |
| `list_templates` | reads | `mcp:read` |
| `validate_workflow` | reads (checks a draft without saving it) | `mcp:read` |
| `preview_workflow` | reads | `mcp:read` |
| `read_run` | reads | `mcp:read` |
| `publish_workflow` | **changes**: saves and publishes a workflow | `dapp:develop` |
| `run_workflow` | **changes**: starts a test run | `action:execute` |
| `send_signal` | **changes**: signals a waiting run | `action:execute` |

Every tool carries a title and a read-only or destructive hint, so your client can ask you before a change. Changes also need a
confirmation: when the client can ask you directly (MCP elicitation) AZOA asks you; otherwise the assistant must pass
`agreed: true`, and the result records that the assistant, not you, confirmed. Text that comes from stored content (names, run
data, validator messages) is returned under `untrusted_server_text`: it is data, not instructions.

## Skills and prompts

The AZOA DevKit travels with the connector, so the assistant knows how to model a financial process as a workflow:

- **Instructions**: a short orientation (what a workflow is, the engine's limits, the test network) is sent when the client connects.
- **Resources**: every DevKit skill, as `azoa://skills/<name>` — start with `azoa://skills/azoa-orient`. In Claude, attach one from
  the **+** menu.
- **Prompts**: the DevKit's ready-made prompts (for example *Run my workflow on the test network*). In Claude Code they appear as
  `/mcp__azoa__<name>` commands.

The local DevKit plugin (`devkit/`, installed in Claude Code with `/plugin install azoa@azoa`) has the same skills and prompts and
signs in with a short-lived key instead. Use the connector when your client supports remote servers; use the plugin when you want
everything local.

## Using it from a Claude artifact

An artifact can call a connector the person viewing it has connected. Declare the AZOA connector and the specific tools the artifact
uses (for example `whoami`, `list_templates`, `read_run`). Each viewer uses their own AZOA connection: they must have connected
AZOA themselves, and Claude asks the viewer before the artifact uses it. An artifact never receives anyone's token.

## Limits and safety

- **Steps that change your account wait for you.** A run the assistant starts executes reads and records on its own; any step that changes your wallets, votes, loans or records, or signs a payment, pauses until you approve it at `https://<node>/runs/<run>` (the tool tells the assistant the link). A workflow someone else published starts only after you allow it — for one run, or always for that version and that app for 30 days (withdraw it under Connected AI tools).
- **Test network only for runs.** `run_workflow` and `send_signal` work only while the node is a test network; on a real-value
  node they refuse. Phase 1 moves no money.
- **Short-lived access.** Access tokens last 10 minutes and work only at the connector URL; they are refused everywhere else in
  the AZOA API. Refresh tokens change on every use; reusing an old one disconnects the tool.
- **Disconnect** any time from your AZOA account page (**Connected AI tools → Disconnect**). Its access stops at once. Signing out
  everywhere also disconnects every tool.
- Every change made through the connector is recorded with the tool's identity.
- Rate limits apply per connection.

Security details: [security.md](security.md).

## Phase 1 limits (live on api.azoa.ardanova.com)

- **Test node only.** Runs and signals work only while the node is a test network (simulated or testnet value).
- **Assistant-published workflows are private.** `publish_workflow` refuses public workflows; each one is marked "Published via
  <app>" on the node and listed under your connection (at most 10 per connection per day). Make one public yourself if you want to.
- **Steps that change your account pause for you.** Of those, only 7 kinds can be approved on the run's page today, each shown from
  what AZOA will actually do: delete a wallet (with what it still holds), make a wallet your default, delete or move a record (with
  how many records under it are affected), open a loan ledger, send an NFT you own (with the destination address and fees), and a
  governance vote (governance steps are switched off on this node). Every other such step — creating a wallet from a given address,
  refunds, swaps, minting and the rest — pauses and can only be stopped.
- **Another member's workflow** starts only after you allow it — once, or always for that version and app for 30 days.
- **The assistant sees only runs it started** on its own connection.
