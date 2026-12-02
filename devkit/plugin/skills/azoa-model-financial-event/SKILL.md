---
name: azoa-model-financial-event
description: Load when turning a real process (an invoice, payout, escrow, split, instalment plan, grant, crowdfund) into an AZOA workflow - choosing steps, marking entry and terminal steps, picking the nearest template, and working around engine limits.
---

# Model a financial event as a workflow

## Method

1. **Write the process as a plain sequence.** "Open invoice, record payment, check balance." One line per step, in order. If two things happen "at the same time", put one first: there are no parallel branches.
2. **Pick the nearest template** from `azoa-template-walkthroughs` and copy its shape. Do not invent step settings; copy them from the template so they pass the publish gate.
3. **Map each line to a step type** (table in `azoa-orient`). Money facts are `LoanOpen` / `LoanRepaymentRecord` / `LoanBalance`; yes/no checks are `GateCheck`; outcome notes are `HolonCreate`; waits are `Condition`.
4. **Mark the ends.** The first step has `isEntry: true`; every last step has `isTerminal: true`.
5. **Connect the steps** with `Control` edges, one next step each. A branch is a `GateCheck` plus one `OnFailure` edge (see `azoa-recovery-arms`).
6. **Pass results by name.** A step reads an earlier step with `{"$from":"upstream.<Step>.<field>"}` (the step directly before) or `{"$from":"run.<Step>.<field>"}` (any step certain to have run). Step names must be unique.
7. **Validate** (`validate_workflow`), fix with `azoa-rules-and-validator`, then `azoa-test-a-run`.

## Worked example: invoice and part payment

Three steps in a line. The first opens a 120.00 ledger (`principal` is `"12000"`, cents as text), the second records 50.00 against it by reading `upstream.Open_invoice.loanId`, the third reads the balance. This body is exactly what `POST /api/Action` accepts; edges point at steps by position in `nodes`.

<!-- devkit:payload invoice-and-payment -->
```json
{
  "name": "Invoice and part payment",
  "description": "Open an invoice, record a payment against it and read what is still owed.",
  "nodes": [
    {
      "name": "Open_invoice",
      "nodeType": "LoanOpen",
      "config": "{\"principal\":\"12000\",\"currencyCode\":\"USD\",\"currencyKind\":\"FiatCurrency\",\"name\":\"Invoice 1001\"}",
      "isEntry": true,
      "isTerminal": false
    },
    {
      "name": "Record_payment",
      "nodeType": "LoanRepaymentRecord",
      "config": "{\"loanHolonId\":{\"$from\":\"upstream.Open_invoice.loanId\"},\"amount\":\"5000\",\"reference\":\"pay-1001-a\"}",
      "isEntry": false,
      "isTerminal": false
    },
    {
      "name": "Check_balance",
      "nodeType": "LoanBalance",
      "config": "{\"loanHolonId\":{\"$from\":\"upstream.Record_payment.loanId\"}}",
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
    }
  ],
  "isPublic": false
}
```
<!-- /devkit:payload -->

## Worked example: a decision

"Issue a receipt only if the invoice is fully paid, otherwise flag it." The gate reads the balance and passes only when `outstanding == '0'`; the failure arm writes the flag.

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

## Engine limits and the workaround for each

| The process says | The engine cannot | Model it as |
| ---------------- | ----------------- | ----------- |
| "the client chooses the amount" | take member input at run time | fix the amount in the step settings; ask the member for it while authoring, then author a workflow per amount |
| "for each contributor" | loop | one pair of steps per contributor, in order (`contributor-payroll`) |
| "pay A and B together" | run branches in parallel | pay A, then B |
| "pay 60/30/10" | do arithmetic | work out the three amounts first and type them as cents (`revenue-split`); the last payout is refused if the total is too high |
| "refund after 14 days if not delivered" | race a deadline against a wait | not possible. Offer a wait for a signal (`escrow-confirmation`) and say that the refund must be a second workflow someone starts |
| "move 50 from Ann's wallet to Bo's" | transfer fungible value between wallets | record it as a ledger payment; state clearly that it is a record, not a transfer |
| "hold the funds until delivery" | hold real funds without operator-registered reserves | ledger step plus a wait; real holds are an operator feature |

When a member's process hits one of these, say which limit it is and show the workaround before building.

## Checklist before you hand it over

- Every step name is unique and every `$from` points at an earlier step that has that field.
- One entry, at least one terminal, nothing unreachable.
- No step has two `Control` edges out or two `OnFailure` edges out.
- Amounts are strings of cents.
