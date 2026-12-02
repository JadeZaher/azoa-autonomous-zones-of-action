---
description: Sign in to AZOA from this harness with a short-lived developer key (test network only).
---

# /azoa:login

The sign-in address is fixed by `AZOA_API_URL` in the environment that launched the harness (there is no flag). Signing in to a non-standard address, or replacing a sign-in to a different one, asks the member to confirm in their own terminal; if the command says it needs an interactive terminal, have the member run it themselves.

1. Run `node "${CLAUDE_PLUGIN_ROOT}/server/cli.mjs" login` in the background and read its output. It prints a link and an 8-character code, then waits (up to 10 minutes). The member may instead run the same command in their own terminal.
2. Tell the member: open the link, type the code, check the request, and approve it **only if they just started this sign-in**. Do not repeat the code anywhere else.
3. When the command prints `Signed in as <name>. Key expires <date>.`, call `whoami` and tell the member, in plain words, the account, whether it is a test network, the scopes and the expiry.

The key is created for the `author` preset (build and test-run workflows, test network only), stored on the member's machine, and never printed or passed to you.

## If the command fails

- "refused": the member needs Developer access (request it at `/developer-access`), or the node is not a test network.
- "expired": run the command again.
- Pairing unavailable: the member creates a key on the **Developer access** page and runs `node "${CLAUDE_PLUGIN_ROOT}/server/cli.mjs" login --paste` **in their own terminal** (it refuses to run without one).

## Rules for you

- Never ask for a key. Never accept one pasted into chat, and never write one to a file in the project.
- Never run `login --paste` yourself.
- If a member pastes a key anyway, tell them to revoke it on the api-keys page and make a new one.
- Load the `azoa-orient` skill for what the member can build next.
