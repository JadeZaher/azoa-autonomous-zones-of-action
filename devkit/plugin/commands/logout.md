---
description: Sign out of AZOA by revoking this harness's key. Needs the AZOA MCP server (not shipped yet).
---

# /azoa:logout

**Requires the AZOA MCP server, which ships in a later DevKit release.**

## When the MCP server is installed

Ask the member to confirm, then have the MCP server revoke its own key and delete the stored copy. Afterwards `whoami` should report that nobody is signed in.

## Until then

The member revokes the key themselves on the **Developer access** page (`/api-keys`) and removes `AZOA_API_KEY` from their terminal environment. Revoking is immediate and cannot be undone; they create a new key to sign in again.
