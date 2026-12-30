---
type: Module Notes
title: Services/Commerce — Marketplace commerce (goods rail, Phase 0a-i)
tags: [commerce, stripe, connect, rail-separation]
---

# Services/Commerce

The **goods rail** (marketplace commerce): card checkout, order splits, earnings holds/release, connected-account payees, batch-of-one payouts, refunds, and webhook ingestion for partner sub-products. Kept strictly separate from the unit rail (`Services/Fiat/**` and `Providers/Fiat/**`).

- Enforced by `tests/AZOA.WebAPI.Tests/Architecture/CommerceRailSeparationTests.cs` (zero references to `Services.Fiat`, `Providers.Fiat`, `FiatOptions`, `FiatRailProvider`; zero hardcoded partner product-name literals in `Services/Commerce/**` and `Controllers/Commerce*.cs`).
- Credential seam enforced by `tests/AZOA.WebAPI.Tests/Architecture/CommerceCredentialSeamTests.cs` (only `Services/Commerce/Credentials/` reads `Commerce:Stripe:*` or constructs `StripeCredentials`).

## DI Registration

Wired in `Program.cs` via:
- `AddCommerceCredentials(configuration)` — node options, credential resolver, circuit breaker, health probe, `IStripeCommerceGateway`, `ICommerceStripeClient`.
- `AddCommerceObjectOwnership()` — `IStripeObjectOwnership` (goods-side ownership check) and `CommerceForeignObjectRecorder`.
- `AddCommerceWebhooks()` — `ICommerceWebhookStore` and `CommerceWebhookService`.
- `AddCommercePayees()` — `ICommercePayeeStore`, `CommercePayeeReadiness`, `CommercePayeeService`, and `CommercePayeeWebhookSink`.
- `AddCommerceMoneyEngine(configuration)` — `CommerceMoneyOptions`, `ICommerceMoneyStore`, `CommerceBalanceReader`, `TenantFundsService`, `CommerceSubProductService`, `CommerceProjectTrackingService`, `CommerceOrderService`, `CommerceOrderWebhookSink`, `CommerceReleaseService`, `CommercePayoutService`, `CommerceRefundService`.

## Endpoints

### Partner / Account-holder (`/api/commerce/*`)
- `POST /api/commerce/sub-products/{subProductId}/orders` — create order + Checkout Session (refuses non-`goods` `item_class` on broker bindings with `counsel_approval_required`, GC5).
- `GET  /api/commerce/sub-products/{subProductId}/orders/{orderId}` — read order detail and ledger state.
- `POST /api/commerce/sub-products/{subProductId}/orders/{orderId}/release` — release held earnings (blocked while any refund is open).
- `POST /api/commerce/sub-products/{subProductId}/payouts/run` — run payouts (batch of one, find-first, checks `UnitLiabilityCeilingMinor`).
- `POST /api/commerce/sub-products/{subProductId}/orders/{orderId}/refunds` — full refund (returns `202` when `awaiting_credentials`; refused reversal posts `reversal_shortfall` and seller debt).
- `POST /api/commerce/sub-products/{subProductId}/payees` — partner invites payee (always starts `invited`; no connected account attached and no Account Link returned).
- `GET  /api/commerce/sub-products/{subProductId}/payees/{payeeId}` — partner-safe status and readiness projection.
- `POST /api/commerce/payees/{payeeId}/accept` — first-party account-holder acceptance (creates/links connected account and activates payee).
- `POST /api/commerce/payees/{payeeId}/onboarding-link` — first-party hosted onboarding link (`Cache-Control: no-store`).

### Webhooks (`/api/commerce/webhooks/stripe/*`)
- `POST /api/commerce/webhooks/stripe/{environment}/account` — account-scoped broker webhook (`[AllowAnonymous]`, rate limit `"fiat-webhook"`, 256 KB cap, signature verified fail-closed, fixed ack body).
- `POST /api/commerce/webhooks/stripe/{environment}/connect` — Connect-scoped broker webhook (same guards; rejects account-scoped events and vice versa).

### Node Operator & Diagnostics (`/api/operator/commerce/*`)
- `POST /api/operator/commerce/sub-products` — register a broker sub-product (`NodeOperatorSession` + `RecentNodeOperatorSession`).
- `GET  /api/operator/commerce/projects` — project tracking summary across registered sub-products (status, binding, environment, readiness).
- `GET  /api/operator/commerce/stripe/readiness?environment=test|live` — Connect readiness diagnostic check for the broker account in the selected environment.

## Authorization

- Operator routes require `NodeOperatorSession` (and `RecentNodeOperatorSession` for mutating registration).
- Partner sub-product routes (`CommerceController`) accept node operators/admins or a tenant principal whose identity matches `subProduct.IdentityTenantId` (API keys also require the provisioning scope via `ProvisioningScopeGate`).
- Partner payee routes (`CommercePayeesController`) accept node operators/admins or a tenant API key with provisioning scope matching `subProduct.IdentityTenantId`.
- Payee acceptance and onboarding-link routes are strictly **first-party** account-holder only: API keys and delegated/child credentials are refused with `403 account_holder_required`.
- Webhook endpoints authenticate exclusively by HMAC signature against `Commerce:Stripe:{env}:{Account|Connect}WebhookSecret[Previous]`; empty secret list fails closed (never skips verification).

## Configuration Slots (`appsettings.json`)

All slots default empty/`null` (**fail-closed** — commerce stays inactive without breaking boot for existing unit-rail deployments):

```json
"Commerce": {
  "UnitLiabilityCeilingMinor": null,
  "StatementDescriptorPrefix": "ESCHERBRID",
  "DefaultHoldDaysAfterDelivery": 0,
  "Stripe": {
    "test": {
      "BrokerAccountId": "",
      "RestrictedKey": "",
      "RestrictedKeyNext": "",
      "AccountWebhookSecret": "",
      "AccountWebhookSecretPrevious": "",
      "ConnectWebhookSecret": "",
      "ConnectWebhookSecretPrevious": ""
    },
    "live": {
      "BrokerAccountId": "",
      "RestrictedKey": "",
      "RestrictedKeyNext": "",
      "AccountWebhookSecret": "",
      "AccountWebhookSecretPrevious": "",
      "ConnectWebhookSecret": "",
      "ConnectWebhookSecretPrevious": ""
    }
  }
}
```

- `UnitLiabilityCeilingMinor: null` (or negative) refuses every payout send (I6).
- Malformed `Commerce:Stripe:*` slots disable commerce and log one critical line naming paths only; the host keeps running so the unit rail is unaffected. See [Credentials/AGENTS.md](file:///home/jade/projects/azoa-autonomous-zones-of-action/Services/Commerce/Credentials/AGENTS.md).

## Invariants (I1–I17)

- **I1** Claim before send, token-bound idempotency key `azoa-cx-<kind>-<rowId>-<creationToken>`.
- **I2** Find-first reconciliation before any create on a stale claim; adopt found objects.
- **I3** One balance reader (`ICommerceBalanceReader`), filtered by `(sub_product_id, environment, binding_id)`.
- **I4** Explicit ledger event types; credits name the row they undo.
- **I5** Reserved vs nettable debt separation.
- **I6** Money switches off by default; unset number refuses.
- **I7** Idempotency keys derive solely from row ids + creation token.
- **I8** No DB transaction spans a Stripe call; exclusion uses claim rows.
- **I9** Webhook body is never an authority; re-fetch authoritative state server-side.
- **I10** Lock order: `commerce_order` -> `commerce_earning` -> `affiliate_commission` -> `payee_account` -> `tenant_funds` (version CAS).
- **I11** Write conflict -> re-read and bounded retry.
- **I12** Environment partition (`test` | `live`) on every money row and query.
- **I13** Tamper-evident hash chains on ledger, policy, and tenant-funds rows.
- **I14** Tenant scope on every read; unknown and disabled ids both return 404.
- **I15** Tenant money isolation: debits only from the causing tenant's sub-balance (never another tenant's), per Stripe account.
- **I16** Ownership from AZOA's own row keyed by `(stripe_account_id, stripe_id)`; unowned objects are quarantined as foreign.
- **I17** Credentials resolve strictly from the binding row (or node context for listed node commands) through `ICommerceCredentialResolver`.
