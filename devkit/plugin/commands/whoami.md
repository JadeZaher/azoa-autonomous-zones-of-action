---
description: Show who is signed in to AZOA, what the key may do and when it expires. Needs the AZOA MCP server (not shipped yet).
---

# /azoa:whoami

**Requires the AZOA MCP server, which ships in a later DevKit release.**

## When the MCP server is installed

Call the `whoami` tool and report, in plain words: the account, the node and whether it is a test network, the scopes the key holds, and when it expires. If it is expired or missing, point the member to `/azoa:login`.

## Until then

The member can check their keys on the **Developer access** page (`/api-keys`): each key lists its scopes and expiry. You cannot read a key and must not ask for one.
