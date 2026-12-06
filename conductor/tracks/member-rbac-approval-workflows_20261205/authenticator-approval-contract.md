---
type: contract
track: member-rbac-approval-workflows_20261205
created: 2026-12-05
status: implemented-node-side
---

# AZOA Authenticator ↔ node: member step approvals (RBAC Phase 1, D2)

Audience: the authenticator-app lane (`azoa-authenticator`, separate repository). The node side is implemented and tested
(`tests/AZOA.WebAPI.IntegrationTests/MemberApprovals/MemberApprovalFlowTests.cs`). The app needs **no new wire format**: a member
step approval is an ordinary `AZOA-APPROVE-v1` step-up request (`packages/protocol/src/envelope.ts`) with a reserved action kind.
Everything below already works with the app's existing enrolment, polling and signing code; the app work is to *render* this kind
well and route the member back to the node.

## When the app sees one

An assistant-started run reaches a custody or value-moving step (wallet create/update/delete/set-default, credential revoke, every
Economic kind). The member opens `/approvals/runs/<runId>` on the node and taps **Send to my authenticator**
(`POST /api/approvals/runs/{runId}/steps/{executionId}/device-request`, first-party session). The node creates one pending request
for the member's newest usable device. No enrolled device ⇒ the node answers `{ "state": "DEVICE_REQUIRED" }` and the step stays
parked; the app is not involved.

## Routes (all existing; device token auth)

Header on every call: `X-Azoa-Device-Token: <deviceId>.<secret>` (from enrolment).

| Purpose | Route | Success | Errors |
|---|---|---|---|
| List pending (includes the summary to show) | `GET /api/stepup/devices/{deviceId}/approvals` | 200, a JSON array of request objects (below), `Cache-Control: no-store` | 401 `UNAUTHORIZED` |
| Approve | `POST /api/stepup/approvals/{requestId}/decision` body `{ "signatures": [{ "alg", "keyId", "sig" }] }` | 200 `{ requestId, status: "approved", decidedAt, digest }` | 401, 404 `NOT_FOUND`, 409 `ALREADY_DECIDED`, 410 `EXPIRED`, 422 `CONTEXT_MISMATCH`/`DIGEST_MISMATCH`/`POLICY_UNMET`/`UNSUPPORTED_ALGORITHM`/`UNEXPECTED_SIGNATURE`/`MISSING_SIGNATURE`/`BAD_SIGNATURE`/`DUPLICATE_ALGORITHM`, 400 `INVALID_REQUEST` |
| Reject | `POST /api/stepup/approvals/{requestId}/reject` (no body, no signature) | 200 `{ status: "rejected" }` | 401, 404, 409, 410 |

"Fetch the summary for one request" = pick the item with that `requestId` from the list: the list item IS the node-authored
request, byte-for-byte what is stored and signed. There is deliberately no second read route.

## The request object (what is shown and what is signed)

```json
{
  "context": "AZOA-APPROVE-v1",
  "requestId": "<32 hex>",
  "issuer": "<Oidc:Issuer>",
  "subject": "<member id, 32 hex>",
  "deviceId": "<device id>",
  "action": {
    "kind": "azoa.workflow.step",
    "summary": "Delete empty wallet Savings (Simulated)",
    "detail": {
      "tenant": "platform | <acting tenant id>",
      "resourceType": "workflow_step",
      "resourceId": "<member approval id, 32 hex>",
      "runId": "<32 hex>", "stepId": "<32 hex>", "stepKind": "WalletDelete",
      "workflowId": "<32 hex>", "publishedVersionHash": "<hash>",
      "frozenInputHash": "<64 hex>", "viewDigest": "<64 hex>",
      "lines": ["Delete empty wallet Savings", "Wallet: Savings (sim…)", "…"]
    },
    "digest": "sha3-256:<64 hex>"
  },
  "issuedAt": 1764950000,
  "expiresAt": 1764950120
}
```

- **Show**: `action.summary` as the title and `action.detail.lines` in order (each `"Label: value"`; the first line repeats the title).
  Every word is written by the node from the step's frozen, typed input — never by the workflow author or the assistant. Show
  `stepKind` and the short `publishedVersionHash` as secondary text. Do not show anything not in this object.
- **Signed bytes**: exactly as for every step-up request: UTF-8 of `canonicalJson(request)` (the whole object above, keys in UTF-16
  code-unit order, `encoding.ts`), signed by every required suite (ES256 P1363 low-S and ML-DSA-65 pure, empty context). The app
  must not re-encode numbers or re-order keys differently; the test vectors in `tests/AZOA.WebAPI.IntegrationTests/StepUp/Vectors`
  apply unchanged.
- **What the signature binds**: `action.digest` = SHA3-256 of `canonicalJson(detail)`; `detail` names the run, step, workflow,
  published version hash and the frozen input hash of that step plus the digest of the page the member saw. When the member then
  confirms on the node, the node rebuilds the detail from the step as it is now and requires the stored digest to match, so an
  approval cannot be used for another run, another step, other parameters or another workflow version. It is consumed once.
- **Expiry**: `expiresAt` is the step-up TTL (`StepUp:ApprovalTtl`, 60–600 s). After it the node refuses the approval; the member
  asks again from the node page. The parked step itself waits up to 2 days (`MemberApproval:Expiry`, max 7 days).

## After the decision

- Approve ⇒ the node page (polling every 3 s) shows "Approved on your authenticator. Confirm below."; the member taps **Approve** on
  the node, which consumes the device approval and continues the run. The app can show "Return to AZOA to finish".
- Reject ⇒ the next read of the run marks the approval `rejected` and stops the run. Nothing else is needed.

## Errors the app should handle specially

`409 ALREADY_DECIDED` (approved elsewhere or decided twice): refresh the list. `410 EXPIRED`: say "This request expired; ask again
from AZOA". `422`: a protocol bug — report, do not retry.
