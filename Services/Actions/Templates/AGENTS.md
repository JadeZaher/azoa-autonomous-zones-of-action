# Services/Actions/Templates — built-in workflow templates

## §why-seeded-actions

Every signed-in member can now author and publish their own workflows (`MemberAuthoring`, see
`Managers/AGENTS.md` §member-authoring), but a member-built workflow has no seeded guide, so the plain-word gallery stays
curated. A member can start any action that is `IsPublic` and `Active` (marketplace rule in
`ActionManager.LoadStartableActionAsync`), under their own identity, after the economic preview. So a
template is a **seeded public Active action** owned by `WorkflowTemplateCatalog.SystemOwnerId`, not a new
storage shape. No authorization, value rule or validation semantic was changed.

## §single-source

`WorkflowTemplateCatalog.All` is the only definition. `WorkflowTemplateBuilder.Build` turns it into an
`ActionDefinition` with ids derived by `StableId` (so the published-version hash is identical on every node
and boot) and puts the presentation half (plain step labels, "How this works", events, rules, needs) in
`Metadata["template.guide"]`. The frontend reads it from the existing `GET /api/action/public`.
`WorkflowTemplateSeedHostedService` upserts at boot, skipping a template whose hash and guide are unchanged;
`ActionTemplates:SeedEnabled=false` (set for integration tests) turns it off.

## §what-the-engine-can-and-cannot-say

Real, used here: ledger steps (`LoanOpen`, `LoanRepaymentRecord`, `LoanBalance`; amounts are USD minor units
as text), `GateCheck` plus one `OnFailure` arm for a yes/no branch, `HolonCreate` records, and waits written
as `_workflow` on a `Condition` step (`manual` = press Continue, `gated` = outside signal, `timer`).
`_workflow` only validates on config-free step types, which is why waits are `Condition` steps.

Not expressible (deliberately not faked): run-time inputs from the member (the engine admits no input on a
normal start, so amounts are fixed in the template), loops over recipients, parallel branches (Control
fan-out is rejected), a wait that races a deadline (so no refund-on-timeout), arithmetic (percentages are typed
amounts), moving fungible value between wallets (`Transfer` and `Grant` are NFT operations), and real held funds
(the `Hold` family needs operator-registered reserves and an existing recipient wallet id).
A recovery arm can only use `upstream.` of its failed source, which has no output, so recovery steps are
records that need no bindings.
