---
name: azoa-recovery-arms
description: Load when a workflow must handle a failed check or step - yes/no branches, holding a payment back, flagging an outcome - or when a run ended failed or skipped steps unexpectedly. Explains the single OnFailure arm per step and the skip cascade.
---

# Recovery arms

A step can end in **success** or **failure**. What happens next is fixed by three rules:

- `single-failure-arm`: a step has at most **one** `OnFailure` connection.
- `skip-cascade`: when a step fails, every step after it is **skipped** unless the failed step has an `OnFailure` arm. The arm is the only way to run something afterwards.
- `failure-needs-recovery-arm`: a failure with no arm ends the run **failed**; with one, the run can still succeed.

So the only branch the engine has is: a step either goes on to its one `Control` successor, or (on failure) to its one `OnFailure` target.

## The yes/no gate

To branch on a condition, use a `GateCheck` step. It **fails** when the condition is false, so the failure arm is your "no" path:

```
Fully_paid (GateCheck)  --Control-->   Issue_receipt   (terminal)
Fully_paid (GateCheck)  --OnFailure--> Flag_unpaid     (terminal)
```

The `GateCheck` settings are `{"predicate": "...", "reads": {...}}`. Two predicate shapes appear in the templates:

- Read an earlier step: `upstream.Check_balance.outstanding == '0'`
- Read a fixed test value from `reads`: `reads.verified == true` with `"reads": {"verified": false}`. Changing that value is how you try the other branch.

Both outcomes must end somewhere: mark the success target and the recovery target `isTerminal`.

## Worked example

This is `paid-in-full-receipt`. Edge 3 to 5 is the failure arm; it is the edge with `"edgeType": "OnFailure"`.

<!-- devkit:payload paid-in-full-receipt -->
```json
{
  "name": "Invoice paid in full, receipt issued",
  "description": "Pay an invoice in full and issue a receipt; otherwise flag it as unpaid.",
  "nodes": [
    {
      "name": "Open_invoice",
      "nodeType": "LoanOpen",
      "config": "{\"principal\":\"8000\",\"currencyCode\":\"USD\",\"currencyKind\":\"FiatCurrency\",\"name\":\"Invoice 1002\"}",
      "isEntry": true,
      "isTerminal": false
    },
    {
      "name": "Record_payment",
      "nodeType": "LoanRepaymentRecord",
      "config": "{\"loanHolonId\":{\"$from\":\"upstream.Open_invoice.loanId\"},\"amount\":\"8000\",\"reference\":\"pay-1002\"}",
      "isEntry": false,
      "isTerminal": false
    },
    {
      "name": "Check_balance",
      "nodeType": "LoanBalance",
      "config": "{\"loanHolonId\":{\"$from\":\"upstream.Record_payment.loanId\"}}",
      "isEntry": false,
      "isTerminal": false
    },
    {
      "name": "Fully_paid",
      "nodeType": "GateCheck",
      "config": "{\"predicate\":\"upstream.Check_balance.outstanding == \\u00270\\u0027\",\"reads\":{}}",
      "isEntry": false,
      "isTerminal": false
    },
    {
      "name": "Issue_receipt",
      "nodeType": "HolonCreate",
      "config": "{\"name\":\"Receipt for invoice 1002\",\"description\":\"Receipt for invoice 1002\",\"providerName\":\"AZOA\"}",
      "isEntry": false,
      "isTerminal": true
    },
    {
      "name": "Flag_unpaid",
      "nodeType": "HolonCreate",
      "config": "{\"name\":\"Invoice 1002 still unpaid\",\"description\":\"Invoice 1002 still unpaid\",\"providerName\":\"AZOA\"}",
      "isEntry": false,
      "isTerminal": true
    }
  ],
  "edges": [
    {
      "sourceNodeId": 0,
      "targetNodeId": 1,
      "edgeType": "Control"
    },
    {
      "sourceNodeId": 1,
      "targetNodeId": 2,
      "edgeType": "Control"
    },
    {
      "sourceNodeId": 2,
      "targetNodeId": 3,
      "edgeType": "Control"
    },
    {
      "sourceNodeId": 3,
      "targetNodeId": 4,
      "edgeType": "Control"
    },
    {
      "sourceNodeId": 3,
      "targetNodeId": 5,
      "edgeType": "OnFailure"
    }
  ],
  "isPublic": false
}
```
<!-- /devkit:payload -->

## What a recovery step can do

A recovery step cannot read the failed step's output (a failed step has none). Make it a **record** (`HolonCreate`) with fixed text, such as "Invoice 1002 still unpaid". Do not bind `$from` in a recovery step.

## Common mistakes

- **Two arms from one step.** Merge them into one record step.
- **Expecting the run to continue after a failure with no arm.** Everything after is skipped and the run ends failed. Put the step that may fail last, or give it an arm.
- **Using a failure arm for "retry".** There are no loops; a retry is a new run (same idempotency key only if you are re-sending the same start, see `azoa-test-a-run`).
- **A gate nobody can fail.** If the test value in `reads` is always true, the arm never runs and a reader will wonder why it is there. Show the failing value in a comment to the member.
