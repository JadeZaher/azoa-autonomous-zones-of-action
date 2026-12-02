---
name: azoa-waits-and-signals
description: Load when a workflow must pause - for a person to confirm (manual), for an outside event (signal), or for time (timer) - and when sending a signal or continuing a paused run.
---

# Waits and signals

A pause is a `Condition` step with a `_workflow` setting. `_workflow` is only valid on config-free step types, which is why waits are `Condition` steps rather than a setting on a ledger step.

| Wait | Setting | The run resumes when | Run status while waiting |
| ---- | ------- | -------------------- | ------------------------ |
| manual (`manual-wait`) | `{"_workflow":{"advance":"manual"}}` | the member continues it (`continue_run`) | Suspended |
| signal (`signal-wait`) | `{"_workflow":{"advance":"gated","gateId":"delivery-confirmed"}}` | a signal with that gate id arrives (`send_signal`) | AwaitingSignal |
| timer (`timer-wait`) | `{"_workflow":{"advance":"timer","resumeInSeconds":3600}}` | the seconds elapse, by itself | AwaitingTimer |

Notes that matter:

- **Manual** completes its own step and then stops before the next one. **Signal** parks *before* the step does its work.
- The gate id is plain text you choose. The step and the signal must use exactly the same id.
- No template uses a timer, so a timer workflow has not been proven end to end. Validate it and say so.
- A pause waits for **one** thing. It cannot wait for a date and a person together, and it cannot race a deadline against a signal, so there is no "refund automatically if not confirmed in 14 days". Model the deadline as a person pressing Continue, or a second workflow.

## Worked example: escrow released on a signal

Four steps. `Wait_for_delivery` parks until the signal `delivery-confirmed`; only then is the release recorded.

<!-- devkit:payload escrow-confirmation -->
```json
{
  "name": "Escrow released on confirmation",
  "description": "Set an amount aside and pay it out only after delivery is confirmed.",
  "nodes": [
    {
      "name": "Open_escrow",
      "nodeType": "LoanOpen",
      "config": "{\"principal\":\"50000\",\"currencyCode\":\"USD\",\"currencyKind\":\"FiatCurrency\",\"name\":\"Escrow 12\"}",
      "isEntry": true,
      "isTerminal": false
    },
    {
      "name": "Wait_for_delivery",
      "nodeType": "Condition",
      "config": "{\"_workflow\":{\"advance\":\"gated\",\"gateId\":\"delivery-confirmed\"}}",
      "isEntry": false,
      "isTerminal": false
    },
    {
      "name": "Release_to_seller",
      "nodeType": "LoanRepaymentRecord",
      "config": "{\"loanHolonId\":{\"$from\":\"run.Open_escrow.loanId\"},\"amount\":\"50000\",\"reference\":\"escrow-release\"}",
      "isEntry": false,
      "isTerminal": false
    },
    {
      "name": "Check_balance",
      "nodeType": "LoanBalance",
      "config": "{\"loanHolonId\":{\"$from\":\"upstream.Release_to_seller.loanId\"}}",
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
    }
  ],
  "isPublic": false
}
```
<!-- /devkit:payload -->

## Driving a paused run

1. Read the run (`read_run`). Its status tells you why it is paused.
2. **Suspended** (manual): call `continue_run` with the run id and the paused step's id, taken from the run's per-step state. In the API this is `POST /api/Action/runs/{runId}/advance` with `{"fromNodeId": "<step id>"}`.
3. **AwaitingSignal**: call `send_signal` with the run id and the gate id; the payload is optional text. In the API: `POST /api/Action/runs/{runId}/signal` with `{"gateId": "...", "payload": null}`.
4. **AwaitingTimer**: do nothing; read the run again later.
5. Read the run again to confirm it moved.

Drive the run as the member who started it. A signal sent with the wrong gate id does not resume anything; check the id against the step's setting.

## Instalments

Repeating "confirm, then record" is the way to model several payments: one manual pause and one payment record per instalment (`instalment-plan`). There is no loop, so the number of instalments is fixed when the workflow is authored.
