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

| Event | Transition that triggers it (previous stored row -> saved row) | Event key |
|---|---|---|
| Funds applied | `OnRampLot` becomes `Issued` | `topup-applied:{lotId}` |
| Payout paid | `FiatPayout` becomes `Paid` | `payout-paid:{payoutId}` |
| Payout failed | `FiatPayout` becomes `Returned` or `Refused` (NOT `NeedsOperator`: a parked payout is the operator's problem, not a member failure) | `payout-failed:{payoutId}` |
| Clawback applied | `FiatReversal` becomes `Recovered` or `PartiallyRecovered` from a non-recovered state | `reversal-clawback:{id}` |

**Transitions, not states.** Each decorator reads the stored row by id BEFORE the CAS save and fires only when the
status class changes. Other code re-saves old `Issued` lots through the same ledger (cash-out reservation in
`OffRampService`, reversal compensation); a state check would announce a top-up that was never announced. No baseline
row (failed read) means no notification. Clawback copy states no amount: a partial refund's figure moves after it fires.

**Off the request path.** The decorator calls `MoneyEventNotifier`, which only claims the dedupe key and enqueues to a
bounded `IMoneyNotificationQueue` (256). `MoneyNotificationDispatcher` (a `BackgroundService`, own token, 10 s per
message) runs `MoneyNotificationDelivery`. A full queue logs Error and drops; it never blocks the money path.

**At-most-once, on purpose.** The claim happens before the send, so a crash, a full queue, or a failed channel loses
that notification rather than duplicating it. Every loss is logged at Error (`LOST` / `was lost`); a claimed key whose
`CompleteAsync` outcome (`push=..;email=..`) is missing means the send never finished. A push skipped for quiet hours or
preferences is DROPPED, not deferred, and does not stop the email. Revisit with an outbox row written in the same
transaction as the save if members need at-least-once.

**Safety rules.**
- *Never breaks money.* Runs after a successful save; every failure is swallowed and the saved result is returned unchanged.
- *Preferences.* Push uses `NotificationAlertCategory.Money`: needs `WebPushEnabled`, honours quiet hours, and is NOT gated by
  `WorkflowUpdatesPush`. Email needs `EmailEnabled` and a provider that sends.
- *No secrets.* Copy is a title plus one sentence; no provider id, key, account or token.
- A container without `IMoneyEventNotifier` registered gets the plain ledger (the decorator is skipped).
