# components/workflows — template gallery, runner, rules reference

| File | Role |
| --- | --- |
| `workflows-home.tsx` | First tab of `/actions`: gallery, opened template, "Your runs". |
| `template-gallery.tsx` | Cards: complexity, step count, needs, unmet-need sentence with its fix, Use template. |
| `template-runner.tsx` | One template: How this works, labelled steps, review and consent, run, result. |
| `run-model.ts` | Joins execution rows with the template guide: step states, recorded events, failures and recovery, the Continue or signal control; plus the local run index. |
| `template-model.ts` | Parses seeded public actions (`metadata["template.guide"]`) and member requirements. |
| `rules.ts`, `rules-panel.tsx` | The rules reference and the server-message explainer. |

A member-published workflow has no seeded guide. The server stamps `community.label = "Community"` and
`community.author` (the author's username as of the publish) into its metadata (`ActionManager`
§member-authoring); `parseCommunity` turns those into guide-less templates (steps fall back to their raw
names) listed under a "Community" heading, distinct from the system templates. The author name is a
snapshot, so a later rename does not follow the workflow.

`../action-builder/workflow-rules.json` is the one list of rules. `tests/AZOA.WebAPI.Tests/Actions/Templates/WorkflowTemplateTests.cs`
feeds each publish rule a deliberately broken graph through the real validators and requires the rule's
`pattern` to match, and requires every rule's `fragment` to still appear in the named server source. Edit a validator
message and that test fails until the JSON follows. The builder's warning list and the server-error list both
read the same sentences (`explainValidationMessage`, `ruleId` on `DagWarning`).

"Your runs" is a per-browser index in `localStorage`: the server lists runs only for an action's owner, and a
member does not own a template. Run state itself always comes from the server.
