---
name: azoa-rules-and-validator
description: Load when a workflow fails to publish or validate, or when checking a draft against the rules. Lists all rules, the server message each produces, and the fix. Use it to turn an error message into a concrete edit.
---

# Rules and the validator

The server enforces **publish rules** when a workflow is published (`POST /api/Action/{id}/validate` runs the same checks without publishing) and the engine follows **run rules** while it runs. Every rule has an id, a plain sentence, the message the server returns, and a fix.

The full, generated list is in `references/rules.md`. Read it when you need a rule's exact message pattern or example.

## Turning an error into an edit

1. Take the message the server returned.
2. Find the rule whose **message pattern** matches it (`references/rules.md`; the machine copy is `devkit/generated/rules.json`, field `pattern`). A pattern with `(?<steps>...)` captures the step names the message is about.
3. Apply that rule's **Fix**. Re-validate. Repeat: the validator can report several problems, and fixing one often exposes the next.

## The ones you will meet most

| Message starts with | Rule | Usual cause |
| ------------------- | ---- | ----------- |
| `No node is marked as entry` / `...not marked as entry (orphans)` | `entry-marked` | forgot `isEntry` on the first step |
| `No node is marked as terminal` | `terminal-marked` | forgot `isTerminal` on the last step |
| `Node 'X' has 2 outgoing Control edges` | `single-next-step` | tried a parallel branch |
| `Node 'X': ... is not guaranteed to have executed` | `inputs-from-earlier-steps` | read a step that is not on every path before this one |
| `Node 'X' (Type): ...` | `step-settings-valid` | wrong or unknown setting for that step type |
| `Cycle detected involving nodes` | `no-cycles` | tried a loop |
| `Edge N: SourceNodeId M does not exist` | `valid-connections` | edge index outside the `nodes` array |

## Rules that are not errors

Run rules (`consent-before-value`, `wallet-on-rail`, `once-per-step`, `ordered-steps`, `skip-cascade`, `failure-needs-recovery-arm`, the three waits, `no-overpayment`) never appear as publish errors. They explain run behaviour: a skipped step, a run that ends failed, a refused payment. Use `read_run` and match what you see to them.

## Do not guess

If a message matches no pattern, show the member the exact text and say it is not a known rule. Do not invent a fix.
