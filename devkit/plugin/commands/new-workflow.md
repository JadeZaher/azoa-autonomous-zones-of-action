---
description: Build a new AZOA workflow from a plain description and validate it.
argument-hint: <what the workflow should do>
---

# /azoa:new-workflow

Build a workflow for: $ARGUMENTS

If a tool answers "Not signed in", send the member to `/azoa:login` first.

1. Load `azoa-orient`, then `azoa-model-financial-event`. Say back, in one plain sentence each, the steps you will build. Name any engine limit the request runs into and the workaround (see the limits table in the skill).
2. Pick the closest template (`list_templates`, or `azoa-template-walkthroughs`) and adapt its exact create payload (`list_templates` with an `id` returns it). Do not invent step settings.
3. Validate (`validate_workflow` with `body` set to the payload; it saves a draft and returns its `actionId`). If it fails, load `azoa-rules-and-validator`, apply the fix for each reported rule, and validate again with the corrected body.
4. Show the member the finished steps in plain words and **stop**. Publishing and running are separate decisions: continue with `azoa-publish-and-share` and `azoa-test-a-run` only when they ask.
