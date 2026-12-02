---
name: azoa-orient
description: Load first for any AZOA task. Explains what an AZOA workflow is, which step types and limits exist, how a member logs in from this harness, and why the test network is safe to experiment on.
---

# AZOA orientation

AZOA runs financial processes as **workflows**: a graph of steps that the server runs one after another, can pause for a person or an outside signal, and can survive restarts. A workflow is authored as JSON (steps plus connections), checked by the server's **publish gate**, then started by a member.

## What you can build today

Step types that work and are used by the built-in templates:

| Step type | Use it to | Notes |
| --------- | --------- | ----- |
| `LoanOpen` | open a ledger (an invoice, budget, escrow, goal) | amounts are USD in cents, as text. Output: `loanId` |
| `LoanRepaymentRecord` | record a payment against a ledger | needs the ledger id from an earlier step. Refused if it exceeds what is owed |
| `LoanBalance` | read what is paid and what is outstanding | output includes `outstanding` |
| `GateCheck` | test a yes/no condition | on "no" the step fails, so its one `OnFailure` arm runs |
| `HolonCreate` | write a record of an outcome | used for receipts and "flagged" notes |
| `Condition` | pause the run | with a `_workflow` setting: wait for a person, a signal, or time |

The ledger steps **record facts**; they do not move money between wallets. Say so to the member.

## Limits (be honest about them)

The engine has no member inputs at run time (amounts are fixed in the workflow), no loops, no parallel branches, no deadline that races a wait (so no refund-on-timeout), no arithmetic (percentages are typed as amounts), and no fungible transfer between wallets. Each limit has a modelling workaround in `azoa-model-financial-event`.

## The test network

The member's node is a **test network**: nothing on it has real value and accounts may be reset. Experiment freely, but never tell a member a workflow "moved real money".

## Logging in from a harness

1. The member runs `/azoa:login`. It prints a link and an 8-character code; the member types the code on that page and approves. The key is created and stored on their machine and is never shown to you.
2. `whoami` confirms who is signed in, what the key may do and when it expires.
3. If the tools say "Not signed in", send the member to `/azoa:login`. If sign-in is unavailable, the member can create a key on the **Developer access** page and use the SDK (`azoa-sdk`, `new AzoaClient({ apiUrl, apiKey })`) in their own terminal.

Never ask for a key, and never accept one pasted into chat. If a member pastes one, tell them to revoke it on the api-keys page.

What is protected and what is not: the key never appears in tool results and goes only to the AZOA address. It is stored in a file in the member's profile, so anything with file or shell access to that folder could read it; it lasts 14 days, works on the test network only, can only author and test-run, and the member can revoke it on the api-keys page. Suggest they deny file access to the folder in their harness settings (see `devkit/mcp-server/AGENTS.md`).

## Where to go next

Pick the skill that matches the task:

- Turning a real process into steps: `azoa-model-financial-event`
- A publish error: `azoa-rules-and-validator`
- Failure handling: `azoa-recovery-arms`
- Waiting for a person, signal or time: `azoa-waits-and-signals`
- Running it and reading the result: `azoa-test-a-run`
- Making it public or invite-only: `azoa-publish-and-share`
- Starting from a worked example: `azoa-template-walkthroughs`

## Built-in templates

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
