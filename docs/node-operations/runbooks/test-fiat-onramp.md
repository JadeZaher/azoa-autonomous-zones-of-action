---
type: runbook
scope: docs/node-operations
---

# Enable and verify the test-mode fiat on-ramp (card -> ARDA)

Owner (`node-owner`) or governance for the price, `platform.genesis` (node-owner) for the partition. Every write needs a login
from the last 10 minutes. The design is in [docs/FIAT-RAIL.md](../../FIAT-RAIL.md); the reasons a checkout is refused are in its
"Registration is not capability" section.

**Guards before every step.** `Fiat__Environment=test`; `Fiat__Test__SecretKey` starts `sk_test_`; no `Fiat__Live__*` or
`Commerce__Stripe__Live__*` variables; `/health` real-value-configuration is Healthy (posture `test-network`). Test mode does not
arm the live-fiat posture (`RealValuePosture` arms LiveFiat only when `Environment=live`).

The per-checkout credit probe runs in **test mode too**: a checkout with no node price, no declared `on-ramp` partition or an exhausted
partition is refused with `RAIL_UNAVAILABLE` before any payment page exists, and the node log names the reason. Do steps 1-2 before 4.

1. **Declare the partition** (platform unit must exist, [platform-token-genesis](platform-token-genesis.md)):
   `POST /api/admin/platform-token/partitions` `{"partitions":{"on-ramp":"100000000"}}`. Amounts are base-unit decimal strings
   (`100000000` = 1,000,000.00 ARDA); re-declaring SETS the budget. Verify with `GET /api/admin/platform-token/partitions`
   (`declared`, `available` per partition) and `GET /api/admin/platform-token` (total `2000000000`, circulating `0`).
2. **Register the node price** (1 ARDA = $0.01, 2 decimals, so 1 cent buys 100 base units):
   `POST /api/operator/fiat/price-schedule`
   `{"chainType":"Algorand","assetId":"778954680","currencyCode":"USD","unitsPerMinorUnit":"100","source":"owner-quote","note":"test price"}`
   -> `version` 1, `status` `Active`. Read back: `GET /api/operator/fiat/price-schedule/Algorand/778954680` (and `/versions`).
   Correct it with `expectedCurrentVersion` set to the version you read; stop selling with `"retire":true`. Re-register at least every
   30 days: an older declaration stops pricing (`PriceScheduleLimits.MaxDeclarationAge`). Do **not** use `POST /api/fiat/price-schedule`:
   that route writes a tenant's own scope and refuses the node operator.
3. **Webhook** in the Stripe dashboard (test mode): `https://<api host>/api/fiat/webhook/stripe`; settlement events
   `checkout.session.completed` and `checkout.session.async_payment_succeeded` (plus `charge.refunded`, `charge.dispute.*`, payout
   events). The signing secret is `Fiat__Test__WebhookSecret`. Probe: create a test customer; `GET /v1/events` shows
   `pending_webhooks=0` when the node answered 2xx (signature verified).
4. **Enable:** `railway variables --set Fiat__Enabled=true` (the only key needed; `Test.IsEnabled`, `AllowedPurposes` and the on-ramp
   defaults ship in `appsettings.json`, return origins already set). Wait for SUCCESS, then `/health` all Healthy.
5. **Check readiness:** `GET /api/operator/fiat/checkout-capabilities` -> `nodeCredit.canCredit` must be `true`; if not, `detail` and
   `operatorAction` say exactly which of steps 1-2 is missing. (`rail.available` and `missingConfigurationKeys` cover step 3-4.)
6. **Buyer gates:** current KYC (a verified invite attestation). Issuance prepares the buyer's custodial wallet itself:
   `CustodialRecipientPreparer` funds about 0.202 ALGO (minimum balance 0.1 + asset 0.1 + 2000 headroom) from the reserve and opts in.
   `Exchange:MaximumRecipientFundingBaseUnits` and `Exchange:MaximumGroupNetworkFeeBaseUnits` gate only `ReserveExchangeManager`,
   not the on-ramp.
7. **Stuck lot:** `GET /api/operator/on-ramp-lots` lists lots needing an operator; `POST /api/operator/on-ramp-lots/intents/{intentId}/resume`
   or `/refund` with `{"reason":"1-512 chars"}` (identified operator, `money.operate`). Resume reuses the original allocation key.

Who can do what: the legacy operator and node-owner do everything above; `governance` registers the price; `operations`/`auditor`
read it (`governance.read`) and read partitions and capabilities (`money.read`); `compliance` holds neither read.
