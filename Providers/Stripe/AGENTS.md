---
type: Module Notes
title: Providers/Stripe — Stripe gateway files
tags: [stripe, fiat, namespace-debt]
---

# Providers/Stripe

Moved from `Providers/Fiat/` on 2026-11-30 (commerce Phase 0a-i, slice s1): `StripeGateway.cs`,
`StripeConnectGateway.cs`, `StripeTransferReversal.cs`, `IStripeRefundGateway.cs`, `FiatHostedCreation.cs`.
Move only, no behaviour change. Adapter invariants are still documented in `Providers/Fiat/AGENTS.md`.

## §namespace-debt

The namespace is intentionally still `AZOA.WebAPI.Providers.Fiat`. Renaming it to
`AZOA.WebAPI.Providers.Stripe` is owed by slice s8 (join) and touches these consumers:

- `Controllers/FiatCheckoutController.cs`
- `Controllers/FiatPayoutController.cs`
- `Controllers/StripeWebhookController.cs`
- `Providers/Fiat/FiatRailProvider.SessionVerdict.cs`
- `Providers/Fiat/FiatRailProvider.Void.cs`
- `Services/Fiat/OffRamp/BankPayoutProcessor.cs`
- `Services/Fiat/OffRamp/FailedBankPayoutRecovery.cs`
- `Services/Fiat/OffRamp/OffRampService.cs`
- `Services/Fiat/OffRamp/PayoutReversalEventHandler.cs`
- `Services/Fiat/OffRamp/TenantPayoutBalanceController.cs`
- `Services/Fiat/OffRamp/TenantPayoutFunding.cs`
- `Services/Fiat/OnRamp/OnRampSettlementHandler.cs`
- `Services/Fiat/StripeWebhookInbox.cs`
- `tests/AZOA.WebAPI.Tests/Fiat/FakeStripe/FakeStripeClientExtensions.cs`
- `tests/AZOA.WebAPI.Tests/Controllers/UnconfiguredRailRefusalTests.cs`

`FiatConsumerErrors` and `FiatPayoutErrors` are declared inside the gateway files and move with them.
`StripeBrandStamp.cs` stays in `Providers/Fiat/`; the moved files will need `using AZOA.WebAPI.Providers.Fiat;`
for it (and `FiatOptions`) after the rename.

## §secrets

Credential-carrying types never print or serialise their secret: `StripeCredentials` redacts `ToString`/`PrintMembers`,
hides the key from the debugger and `[JsonIgnore]`s it (equality still includes it). Guarded by
`StripeCredentialsRedactionTests` (`tests/AZOA.WebAPI.Tests/Fiat/`). New secret-bearing records must follow suit.
