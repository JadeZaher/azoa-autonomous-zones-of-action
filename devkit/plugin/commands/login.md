---
description: Sign in to AZOA from this harness with a short-lived developer key. Needs the AZOA MCP server (not shipped yet); see the fallback below.
---

# /azoa:login

**Requires the AZOA MCP server, which ships in a later DevKit release.** Until it is installed this command cannot sign you in.

## When the MCP server is installed

1. Tell the member to run `azoa login` **in their own terminal**, not through you. It prints a short code and opens the AZOA pairing page; the member types the code there and approves.
2. The key is created for the `author` preset (build and test-run workflows, test network only), stored on the member's machine, and never shown to you.
3. Call `whoami` to confirm the account, scopes and expiry, and tell the member the result in plain words.

## Until then

1. The member signs in to their AZOA node and requests Developer access if they do not have it.
2. On the **Developer access** page (`/developer-access`) they request access if needed and create a key with the `dapp:develop` and `action:execute` scopes and a short lifetime.
3. They put it in their **own terminal** as `AZOA_API_KEY` (with `AZOA_API_URL` for the node) and use the SDK: `new AzoaClient({ apiUrl, apiKey })` from `azoa-sdk`.

## Rules for you

- Never ask for a key. Never accept one pasted into chat, and never write one to a file in the project.
- If a member pastes a key anyway, tell them to revoke it on the api-keys page and make a new one.
- Load the `azoa-orient` skill for what the member can build next.
