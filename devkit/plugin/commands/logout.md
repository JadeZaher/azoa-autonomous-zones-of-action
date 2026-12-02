---
description: Sign out of AZOA by revoking this harness's key and deleting the stored copy.
---

# /azoa:logout

Ask the member to confirm. Then run `node "${CLAUDE_PLUGIN_ROOT}/server/cli.mjs" logout`. It revokes the key on the server and deletes the stored copy; the stored copy is deleted even if the server cannot be reached.

If it says it could not confirm the revoke, tell the member to revoke the key on the **API keys** page (`/api-keys`). Afterwards any AZOA tool answers "Not signed in. Run /azoa:login."
