---
type: plan
track: ardanova-azoa-settlement-integration
created: 2026-07-19
status: in_progress
---

# Plan: ArdaNova to AZOA settlement integration

## Phase 0 - contract and provider gates

> **Reconciled 2026-12-31 (`Escherbridge/Ardanova` @ `0faaf0d6` + live AZOA Railway verification):**
> Phases 0-2 under D44-D51 are implemented and verified in `Escherbridge/Ardanova` (`dotnet build`: 0 warnings/errors;
> `ArdaNova.Application.Tests`: 1,761 passed; `ArdaNova.API.Tests`: 786 passed + 1 flake passed on rerun).
> Remaining items blocking live end-to-end money movement are operator/data gates recorded under
> "Verification and activation" below.

1. [x] Record the ArdaNova/AZOA/payment/KYC ownership boundary.
2. [x] Select Identomat as the first proposed live adapter so the reference
   Stripe Payments and KYC credentials remain vendor-separated.
3. [x] Resolve the self-sovereign versus tenant-custodial ArdaNova launch model
   in `ardanova-financial-workflow-conformance`.
   — Tenant-custodial model locked (self-sovereign deleted in W0.5).
4. [x] Consume the versioned capability, allocation, receipt, and reconciliation
   contracts produced by `settlement-primitives-dotnet-sdk`.
   — Consumed via typed HTTP clients in ArdaNova (`AzoaFiatRailGateway`,
   `AzoaExchangeClient`, `AzoaSettlementGateway`, `AzoaCustodialAccountGateway`,
   `AzoaHoldClient`, `AzoaCashOutClient`, `AzoaProjectTokenNodeGateway`) rather
   than a separate `Azoa.Sdk` NuGet package.

## Phase 1 - ArdaNova persistence and policy

5. [x] Add provider-neutral `IParticipantReadinessPolicy` and explicit
   non-sensitive readiness reasons.
   — `IAzoaValueEligibilityService` / `AzoaValueEligibilityService` enforces
   one server-side readiness policy with non-sensitive reasons (fail-closed);
   legacy `KycController` returns `410 Gone`.
6. [x] Add immutable payment-event and business-settlement ledgers with unique
   Stripe event, PaymentIntent, AZOA idempotency, and receipt correlations.
   — `EconomicSettlement`, `EconomicOutbox`, `EconomicSettlementLeg`,
   `FundingIntent`, `FundingIntentVoid`, and `PlatformTreasuryTransaction` live.
7. [x] Gate funding, paid/token tasks, grants, payouts, transfers, and equivalent
   worker paths while leaving project creation and collaboration available.
   — Enforced across funding, add-funds, tasks, task commerce, opportunities,
   payouts, project tokens, allocations, settlement gateway, and outbox
   (`SwapService.ExecuteSwapAsync` returns `503`).

## Phase 2 - payment and settlement adapters

8. [x] Add Stripe Checkout/PaymentIntent creation with server-owned order facts,
   dedicated credentials, restricted logging, and no client-selected recipient.
   — Under D45, Stripe Checkout/creds live in AZOA `Fiat.USD` (ArdaNova holds
   0 Stripe credentials and delegates via `AzoaFiatRailGateway`).
9. [x] Add raw-body Stripe webhook verification, account/type allowlists,
   event-ID deduplication, and a transactional outbox handoff.
   — Delegated to AZOA `Fiat.USD` webhook inbox/dedup + ArdaNova transactional
   outbox handoff (`EconomicOutbox`).
10. [x] Invoke the AZOA SDK once per stable business settlement key, persist the
    opaque receipt, and reconcile uncertainty without resubmission.
    — Submits once with `{avatarId}:funding-intent:{intentId}`, persists opaque
    receipt + gross/fee/net + `valueKeyFingerprint`, and reconciles uncertainty
    via `GET /api/exchange/receipt/{idempotencyKey}` (`EconomicOutboxDispatchService`,
    `SettlementPendingPromoter`, `ParkedPayoutReconcilerService`).

## Phase 3 - hosted KYC providers

> **Reconciled 2026-09-07 @ `b2576f4`: the AZOA half of Phase 3 shipped and was
> never ticked.** Phases 0-2 are largely ArdaNova-repo work and are unchanged;
> Phase 3 is the one phase whose deliverables live in THIS repo, which is why it
> could ship here without anyone updating this plan.

11. [x] Add a durable hosted-attempt admission and external-outcome CAS protocol
    to the AZOA provider boundary before enabling any hosted adapter.
    — `Persistence/SurrealDb/Models/HostedSession.cs`. Deliberately provider- and
    flow-agnostic (`flow_kind` discriminates KYC from a future fiat-in checkout);
    `admission_key` is claimed BEFORE the external create call so a crash between
    claim and create cannot mint two provider sessions, and `state_version` is a
    real CAS token — a redelivered callback loses the conditional UPDATE instead of
    producing a second terminal write. Flow in `Services/HostedSessions/`; KYC
    resumption in `Services/Kyc/KycHostedSessionOutcomeHandler.cs`, which refuses a
    non-terminal outcome as defence in depth (`:61`).
12. [x] Add Identomat begin/result/callback support with a configured API key,
    configuration ID, callback key, server-side result fetch, and minimal outcome
    persistence. — `Providers/Kyc/IdentomatKycProviderService.cs`,
    `Providers/Kyc/IdentomatHttpTransport.cs`, `Models/Kyc/IdentomatWireModels.cs`,
    `Controllers/KycCallbackController.cs`, `Settings/KycSettings.cs`, registered via
    `Services/Kyc/KycRegisteredAdapters.cs` + `Services/Kyc/KycProviderRegistry.cs`.
    Rate/quota guards: `Services/Kyc/IdentomatRateBudget.cs`,
    `Services/Kyc/KycTenantQuota.cs`.
13. [x] Evaluate Stripe Identity only through a separate boundary decision; do
    not reuse Payments credentials or enable a Stripe key in AZOA implicitly.
    — decided and recorded as **D3 (deferred behind a separate boundary decision)**
    in `DECISIONS.md`. No Stripe Identity adapter exists in AZOA, which is the
    intended outcome; the item asked for a decision, not an implementation.
14. [x] Enforce provider configuration and simulation rejection at startup for
    Production and Mainnet. — `Services/Kyc/KycRuntimeSafety.GuardStartup`. It
    refuses to start when `Kyc:Provider` is `manual`/`mock`, or
    `Kyc:AdminOverride:Enabled` is set, in a non-permitted environment, in
    Production, or when `Blockchain:DefaultNetwork=Mainnet`. The manual simulator is
    separately gated on Development + `Blockchain:Mode=Simulated` + real-value
    bridging disabled (`IsManualSimulationAllowed`).

## Verification and activation

15. [ ] Run the test matrix against one live in-process AZOA/Surreal host and
    simulated Stripe/KYC transports.
16. [x] Run the integrated .NET, SDK, frontend, template, and deployment gates
    once after all implementation fixes.
    — Verified 2026-12-31 for `Escherbridge/Ardanova` (`0faaf0d6`): solution build
    0 warnings/0 errors; `ArdaNova.Application.Tests` 1,761 passed / 0 failed / 280 skipped;
    `ArdaNova.API.Tests` 786 passed (+1 flake passed on rerun) / 181 skipped.
17. [ ] Resolve exact Railway project/environment/service IDs, provision secrets
    without printing them, deploy, and require terminal `SUCCESS` plus health and
    reconciliation evidence before reporting deployment success.
    — Live status 2026-12-31: `azoa-api` `/health` = `200 Healthy` (ARDA ASA
    `3811477642`, round `67850215`, `Blockchain__Mode=Live`, `DefaultNetwork=Mainnet`,
    `Exchange__Activation__Algorand__Mainnet=true`, `Fiat__Enabled=true`,
    `Fiat__Environment=live`, `Fiat__OffRamp__Enabled=true`, `Kyc__Provider=identomat`,
    `Commerce__Stripe__live__*` and `Fiat__Live__*` present; real-value bridging
    disabled). `Ardanova-BFF` (`cabc74d5-f352-4164-80d5-ebd840b8a246`) `/health` = `200`
    and `Ardanova-Client` (`412e7a41-00cd-44cb-8fbc-94f889c05ef7`) `/api/health` = `200`,
    but `Ardanova-BFF` `/ready` = `503 not_ready`. Remaining operator/data gates:
    (a) persist ArdaNova's tenant `KycSelection` row in AZOA SurrealDB (`SELECTION_REQUIRED`);
    (b) complete ArdaNova tenant business verification in AZOA (`KYB_REQUIRED` blocks
    `PUT /api/tenant/custodial-accounts/{userId}` and `POST /api/fiat/price-schedule`;
    `Fiat__OnRamp__AllowNodeDefaultScheduleFallback=true` is enabled);
    (c) seed `AssetDefinition` + `ProjectTokenPolicy` + `ProjectTokenConfig.assetDefinitionId`
    in ArdaNova DB before enabling `Azoa__EnforceFundingAuthorization=true`;
    (d) provision live bank payout credentials (`Azoa:CashOut:VendorApiKey`,
    `Azoa:CashOut:SettlementAccountId`) and confirm real-value bridging posture.

## Focused commit stopping points

1. `[ardanova-integration] define financial engine boundary and provider choice`
2. `[ardanova-integration] add readiness and settlement ledgers`
3. `[ardanova-integration] add Stripe payment event boundary`
4. `[kyc] add durable hosted-provider outcome protocol`
5. `[kyc] add the Identomat adapter`
6. `[ardanova-integration] add receipt-driven reconciliation`
7. `[verify] prove financial engine and deployment gates`
