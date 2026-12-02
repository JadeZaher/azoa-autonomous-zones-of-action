---
description: Build a new AZOA workflow from a plain description and validate it. Skills work now; the validate, publish and run tools need the AZOA MCP server (not shipped yet).
argument-hint: <what the workflow should do>
---

# /azoa:new-workflow

Build a workflow for: $ARGUMENTS

**The tools named below (`list_templates`, `validate_workflow`, `preview_workflow`, `publish_workflow`, `run_workflow`) belong to the AZOA MCP server, which ships in a later DevKit release.** The modelling steps work today.

1. Load `azoa-orient`, then `azoa-model-financial-event`. Say back, in one plain sentence each, the steps you will build. Name any engine limit the request runs into and the workaround (see the limits table in the skill).
2. Pick the closest template (`list_templates`, or `azoa-template-walkthroughs`) and adapt its exact body. Do not invent step settings.
3. Validate (`validate_workflow`). If it fails, load `azoa-rules-and-validator`, apply the fix for the matching rule, and validate again.
4. Show the member the finished steps in plain words and **stop**. Publishing and running are separate decisions: continue with `azoa-publish-and-share` and `azoa-test-a-run` only when they ask.

## Until the MCP server is installed

Produce the workflow body (the JSON `POST /api/Action` accepts) and give it to the member. They create it from the builder on their node (Actions, then Build), or send it with the SDK using their own API key from the **Developer access** page, then run the server's validate and publish from there. Do not ask for their key.
