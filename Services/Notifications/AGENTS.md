---
type: Module Notes
title: Services/Notifications — member notification channels
tags: [notifications, web-push, email, money]
---

# Services/Notifications

Web Push fan-out (`IMemberNotificationFanoutService`) honours the member's stored preferences
(`UserNotificationPreference`). Email goes through `OutboundMailService` (audited in `email_outbox`).

## §money-events — funds applied, payout paid/failed, clawback (GL-9)

`IMoneyEventNotifier` sends one Web Push + one email per money event.

**Hook point: ledger decorators, not handlers.** Every state change of the three money rows is a
compare-and-swap `UpdateIfVersionAsync` on its ledger, so `Services/Fiat/MoneyNotifyingLedgers.cs`
decorates those ledgers (registered in `OnRampRegistration`, `ReversalRegistration`,
`OffRampRegistration`). One seam per row covers the settlement webhook, the recovery sweep, the
operator replay and `BankPayoutReconciliationWorker`, and needs no edit to `OffRampService` or the rail provider.

| Event | Ledger save that triggers it | Event key |
|---|---|---|
| Funds applied | `OnRampLot` saved `Issued` | `topup-applied:{lotId}` |
| Payout paid | `FiatPayout` saved `Paid` | `payout-paid:{payoutId}` |
| Payout failed | `FiatPayout` saved `Returned` / `Refused` / `NeedsOperator` | `payout-failed:{payoutId}:{status}` |
| Clawback applied | `FiatReversal` saved `Recovered` / `PartiallyRecovered` | `reversal-clawback:{id}:{status}` |

**Safety rules.**
- *Never breaks money.* The notifier runs after the save has succeeded and swallows everything (10 s budget,
  each channel guarded separately). The decorator swallows too. The saved result is returned unchanged.
- *Idempotent.* The notifier claims `money-notify:{eventKey}` in `IIdempotencyStore` before sending; a replayed
  webhook, a re-run reconcile pass or a re-saved terminal row loses the claim and sends nothing. The trade is
  at-most-once: a crash between claim and send drops that notification rather than duplicating it.
- *Preferences.* Push uses `NotificationAlertCategory.Money`: needs `WebPushEnabled`, honours quiet hours, and is
  NOT gated by `WorkflowUpdatesPush` (money is not a "workflow update"). Email needs `EmailEnabled` and a provider that sends.
- *No secrets.* Copy is title + one sentence with a formatted amount; no provider id, key, account or token.
- A container without `IMoneyEventNotifier` registered gets the plain ledger (the decorator is skipped).
