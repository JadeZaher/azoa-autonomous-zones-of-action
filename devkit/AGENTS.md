# AZOA DevKit

Skills, prompts and commands that let a member build, validate, publish and test AZOA financial workflows from a coding harness, on a **test network**. This file is the portable entry for any harness; Claude Code installs `plugin/` as a plugin.

## Remote connector

The same skills, prompts and template catalogue are also served by the node's public MCP connector at `https://<node>/mcp`
(OAuth sign-in, no key file; see `docs/connector/README.md`). The connector embeds these files at build, so this folder stays the one
source of truth. This local plugin and its server are unchanged.

## For an agent using the kit

1. Read `plugin/skills/azoa-orient/SKILL.md` first, then the skill that matches the task. Each skill is a folder with a `SKILL.md` (front matter `name`, `description`); load one when its description fits.
2. `plugin/prompts/` has ready-to-paste prompts that name the skills to use.
3. `plugin/commands/` holds the `/azoa:*` commands. They use the plugin's local MCP server (`plugin/server/`, started by `plugin/.mcp.json`); see `mcp-server/AGENTS.md`.

### Safety rules

- **Never ask for, accept or store an API key.** The local server stores it itself; `login --paste` is typed only in the member's own terminal. If one appears in chat, tell the member to revoke it on the api-keys page.
- What holds: the key never appears in tool results or CLI output, and is sent only to the standard AZOA address, loopback, or the origin named in `AZOA_API_URL` at launch. What does not: the key sits in a file in the member's profile, so an agent with file or shell access to that folder can read it. It lasts 14 days, works on a test network only, carries authoring scopes only, and is revocable on the keys page. Add the deny rule in `mcp-server/AGENTS.md` (section "Recommended harness deny rule").
- Run and publish are confirmed by the member directly when the client supports elicitation; otherwise only the assistant's `agreed: true` stands in, and the tool result says so. Set it only after the member has said yes.
- Everything runs on a test network. Say "recorded on the test network", never "paid".
- Preview and get the member's consent before any start; persist the idempotency key before sending it.
- Do not invent step settings: copy them from a template (`plugin/skills/azoa-template-walkthroughs/references/templates.md`).
- Be honest about engine limits (no member input at run time, no loops, no parallel branches, no deadline racing a wait, no arithmetic, no fungible transfer between wallets).

## Layout

```
devkit/
  AGENTS.md                this file
  rule-fixes.json          hand-written fix per rule id (generator input)
  generated/
    rules.json             generated from workflow-rules.json
    templates.json         exported from the server's template catalogue
  plugin/
    .claude-plugin/plugin.json
    commands/              login, whoami, logout, new-workflow
    prompts/               one prompt per file: "# Title" then the prompt text
    skills/<name>/SKILL.md eight skills; references/ is generated
  plugin/.mcp.json         starts plugin/server/index.mjs
  plugin/server/           MCP server + CLI, plain ESM, no dependencies, no build; data/ is generated
  mcp-server/              tests and rationale for plugin/server (devDependency on the MCP SDK only)
```

Repo-root `.claude-plugin/marketplace.json` points at `./devkit/plugin`. Install in Claude Code: `/plugin marketplace add JadeZaher/azoa-autonomous-zones-of-action`, then `/plugin install azoa@azoa`.

## §single-source

Three committed inputs feed everything; nothing derived is hand-edited.

| Input | Owner | Feeds |
| ----- | ----- | ----- |
| `frontend/src/components/action-builder/workflow-rules.json` | builder; pinned to the validators by `WorkflowTemplateTests` | `generated/rules.json`, `references/rules.md`, docs Rules page |
| `devkit/generated/templates.json` | exported from `WorkflowTemplateCatalog` by `DevKitCatalogExportTests` | `references/templates.md`, example bodies in skills, docs Templates page |
| `devkit/rule-fixes.json`, `plugin/prompts/*.md` | this kit | rules reference, docs Harness page |

`node scripts/build-devkit.mjs` regenerates every output offline. Skills carry `<!-- devkit:payload <template-id> -->` and `<!-- devkit:template-index -->` marker pairs; the generator rewrites what sits between them with the catalogue's exact create body, so an example can never differ from a template that passes the publish gate. Docs data lands in `frontend/src/app/developers/_generated/`.

Why templates are exported by a test: the catalogue is C# built by helper functions, so the only robust offline reader is the C# itself. After changing `WorkflowTemplateCatalog.cs`, run `AZOA_DEVKIT_EXPORT=1 dotnet test tests/AZOA.WebAPI.Tests -m:1 --filter FullyQualifiedName~DevKitCatalogExportTests`, then `node scripts/build-devkit.mjs`. CI fails if either committed output is stale (the dotnet job compares the export; the `devkit` job regenerates and runs `git diff --exit-code`).

Adding a rule to `workflow-rules.json`: also add its fix to `rule-fixes.json` (the generator warns when missing), then regenerate.

Tests: `node --test scripts/build-devkit/lib.test.mjs` (generator, and that every example body in a skill equals a catalogue template); `cd devkit/mcp-server && npm ci && npm test` (server and CLI).
