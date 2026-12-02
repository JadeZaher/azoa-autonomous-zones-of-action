---
name: azoa-template-walkthroughs
description: Load to start from a worked example. Describes each built-in AZOA workflow template (invoice, receipt, instalments, milestone payout, revenue split, escrow, payroll, crowdfunding) with its steps, settings, limits and the exact create body. Pick the closest and adapt it.
---

# Template walkthroughs

Every template here passes the real publish validators, so copying one and changing only amounts, names and the number of repeated pairs is the safest way to build.

## Choosing

<!-- devkit:template-index -->
| Id | Name | Level | Steps | Outcome |
| -- | ---- | ----- | ----- | ------- |
| `invoice-and-payment` | Invoice and part payment | starter | 3 | Open an invoice, record a payment against it and read what is still owed. |
| `paid-in-full-receipt` | Invoice paid in full, receipt issued | starter | 6 | Pay an invoice in full and issue a receipt; otherwise flag it as unpaid. |
| `instalment-plan` | Instalment plan | intermediate | 11 | Collect an invoice in three payments, each confirmed by you before it is recorded. |
| `milestone-payout` | Milestone payout | intermediate | 8 | Pay a budget out in tranches as each milestone is approved; hold back a tranche whose evidence is rejected. |
| `revenue-split` | Revenue split | intermediate | 6 | Share a sale among three people by percentage, and confirm nothing is left over. |
| `escrow-confirmation` | Escrow released on confirmation | intermediate | 4 | Set an amount aside and pay it out only after delivery is confirmed. |
| `contributor-payroll` | Contributor payroll with verification | advanced | 8 | Pay contributors one by one; a failed verification holds that payment for review and stops the batch. |
| `crowdfunding-threshold` | Crowdfunding with a goal | advanced | 8 | Collect pledges against a goal; capture them if the goal is met, otherwise record that they are returned. |
<!-- /devkit:template-index -->

Rules of thumb:

- One payment against one invoice: `invoice-and-payment`.
- A decision with a "no" path (receipt or flag, funded or returned): `paid-in-full-receipt`, `crowdfunding-threshold`.
- A person confirms each stage: `instalment-plan`, `milestone-payout`.
- Several payees in order: `revenue-split`, `contributor-payroll`.
- Wait for an outside event: `escrow-confirmation`.

## Using one

1. Read its section in `references/templates.md`: situation, steps, settings, limits, and the **exact body** for `POST /api/Action`.
2. Copy the body. Change amounts (cents, as text), the names inside settings, and references such as `pay-1001-a` (each payment reference must be distinct).
3. To add a repetition (another instalment, payee or backer) copy a pair of steps, give them new unique names, point the `$from` bindings at the right earlier step and extend the edges. Do not break the chain: one `Control` edge out of each step.
4. Validate (`azoa-rules-and-validator`), then run it (`azoa-test-a-run`).

Each template states its own limit (for example "no loop over recipients"). Repeat it to the member when they ask for more than the template can do.

## Where the templates come from

`references/templates.md` is generated from the server's template catalogue; do not edit it. If a template looks wrong, the catalogue is the source (`Services/Actions/Templates/WorkflowTemplateCatalog.cs`).
