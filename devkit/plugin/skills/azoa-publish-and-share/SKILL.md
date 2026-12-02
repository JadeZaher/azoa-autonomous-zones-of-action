---
name: azoa-publish-and-share
description: Load when publishing a workflow, taking it back to draft, or deciding who may run it - private, open to everyone on the node, or invite-only - and when handling access requests.
---

# Publish and share

## Draft to Active

A new workflow is a **Draft** and private to its author. **Publish** runs the full validation stack and, if it passes, flips it to **Active**:

```
Draft --publish--> Active --unpublish--> Draft
```

- `publish_workflow` (API `POST /api/Action/{id}/publish`). The tool asks the member directly when the client supports it; otherwise set `agreed: true` only after they have said yes, and the result will state that the confirmation came from the assistant. A failure returns the messages from `azoa-rules-and-validator`; nothing changes.
- Only an **Active** workflow can be started. Starting also re-checks that it is still Active.
- **Unpublish** (`POST /api/Action/{id}/unpublish`) is refused while any run of it is still going. Wait for the runs to finish.
- A published version has a **version hash**. Consent given in a preview is tied to that hash, so publishing a changed version asks runners to preview again.

Authoring and publishing need the Developer role on the member's account, and an API key with the `dapp:develop` scope. If the server answers 403, tell the member to request Developer access.

## Who can run it

| Setting | Effect |
| ------- | ------ |
| private (the default; `isPublic: false`) | only the owner starts it |
| public (`isPublic: true`) and Active | anyone on the node can find it in the public list and start it **under their own account**, after previewing and consenting |
| run access `InviteOnly` | only the owner and invited members may run or fork it |

- Set run access: `PUT /api/Action/{id}/run-access` with `{"runAccess": "InviteOnly", "invitedUserIds": [...]}` (or `"Open"`).
- Invite one member: `POST /api/Action/{id}/invite` with `{"userId": "..."}`; remove with `DELETE /api/Action/{id}/invite/{userId}`.
- A member who cannot run it can ask: `POST /api/Action/{id}/access-requests`. The owner reads them (`GET /api/Action/{id}/access-requests`) and decides with `POST /api/Action/access-requests/{requestId}/decision` and `{"approve": true, "reason": "..."}`.

A run is always owned by the member who **starts** it, with provenance back to the author. The author does not see or control other people's runs.

## Before you make it public

- Walk it through `azoa-test-a-run` yourself on the test network first.
- Make sure the workflow name and the step names read well to a stranger: they appear in the preview.
- Remember that a public workflow's steps and settings are visible to everyone who can see it.
- Say plainly which limits apply (see `azoa-orient`), so runners know what it records and what it does not do.

The built-in templates are public Active workflows owned by the system; runners can start them without any authoring rights.
