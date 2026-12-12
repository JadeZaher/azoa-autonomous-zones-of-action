// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Fiat.OffRamp;
using AZOA.WebAPI.Services.Fiat.OnRamp;
using AZOA.WebAPI.Services.Fiat.Reversal;
using AZOA.WebAPI.Services.Notifications;
using SurrealForge.Client;

namespace AZOA.WebAPI.Services.Fiat;

/// <summary>
/// Member-facing copy and event keys for money notifications. Short plain text; never a provider id, key or secret.
/// Each key is unique per (record, outcome) so a replay or rerun resolves to the same key.
/// </summary>
public static class MoneyNotificationCopy
{
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
        { "JPY", "KRW", "VND", "CLP", "UGX", "XAF", "XOF" };

    public static string FormatMoney(long minorUnits, string currency)
    {
        var amount = ZeroDecimalCurrencies.Contains(currency)
            ? minorUnits.ToString("N0", CultureInfo.InvariantCulture)
            : (minorUnits / 100m).ToString("N2", CultureInfo.InvariantCulture);
        return $"{amount} {currency.ToUpperInvariant()}";
    }

    public static bool TryReadUser(string? link, out Guid userId)
    {
        userId = Guid.Empty;
        var id = SurrealLink.FromLink(link);
        return id is not null && Guid.TryParseExact(id, "N", out userId);
    }

    /// <summary>Funds applied: the lot has just become Issued (not merely is Issued).</summary>
    public static MoneyNotification? ForLot(OnRampLot previous, OnRampLot saved)
        => saved.Status == OnRampLotStatuses.Issued && previous.Status != OnRampLotStatuses.Issued
            && TryReadUser(saved.SubjectUserId, out var user)
            ? new(user, $"topup-applied:{saved.Id}", "money.funds_applied", "Funds added",
                $"Your {FormatMoney(saved.FiatMinorUnits, saved.CurrencyCode)} top-up was applied to your account.", "/wallet")
            : null;

    /// <summary>Paid, or failed (Returned/Refused only; a parked NeedsOperator payout is not announced), on first arrival.</summary>
    public static MoneyNotification? ForPayout(FiatPayout previous, FiatPayout saved)
    {
        if (!TryReadUser(saved.SubjectUserId, out var user)) return null;
        var amount = FormatMoney(saved.AmountMinorUnits, saved.CurrencyCode);
        if (saved.Status == FiatPayoutStatuses.Paid && previous.Status != FiatPayoutStatuses.Paid)
            return new(user, $"payout-paid:{saved.Id}", "money.payout_paid", "Payout sent",
                $"Your {amount} payout was paid to your bank.", "/wallet");
        if (IsFailed(saved.Status) && !IsFailed(previous.Status))
            return new(user, $"payout-failed:{saved.Id}", "money.payout_failed", "Payout failed",
                $"Your {amount} payout did not go through and was not sent.", "/wallet");
        return null;
    }

    private static bool IsFailed(string? status) => status is FiatPayoutStatuses.Returned or FiatPayoutStatuses.Refused;

    /// <summary>Clawback applied, once per reversal. No amount: a partial refund's figure moves after this fires.</summary>
    public static MoneyNotification? ForReversal(FiatReversal previous, FiatReversal saved)
    {
        if (!IsRecovered(saved.Status) || IsRecovered(previous.Status) || !TryReadUser(saved.SubjectUserId, out var user)) return null;
        var what = saved.Kind == FiatReversalKinds.Dispute ? "dispute" : "refund";
        return new(user, $"reversal-clawback:{saved.Id}", "money.clawback_applied", "Funds reclaimed",
            $"A {what} on one of your top-ups was applied, and the matching funds were taken back from your account.", "/wallet");
    }

    private static bool IsRecovered(string? status) => status is FiatReversalStatuses.Recovered or FiatReversalStatuses.PartiallyRecovered;
}

/// <summary>
/// Reads the stored row BEFORE the compare-and-swap save and notifies only on a transition into a notifying status.
/// A failed read or save notifies nothing; a notifier problem can never change the write's result.
/// </summary>
internal static class MoneyNotifyAfterSave
{
    public static async Task<AZOAResult<T>> RunAsync<T>(
        Func<Task<T?>> readPrevious, Func<Task<AZOAResult<T>>> save, IMoneyEventNotifier notifier,
        Func<T, T, MoneyNotification?> build, CancellationToken ct) where T : class
    {
        T? previous = null;
        try { previous = await readPrevious(); } catch (Exception) { /* no baseline: notify nothing */ }
        var saved = await save();
        try
        {
            if (previous is not null && !saved.IsError && saved.Result is { } row && build(previous, row) is { } notification)
                await notifier.NotifyAsync(notification, ct);
        }
        catch (Exception) { /* money is already saved; the notifier logs its own failures */ }
        return saved;
    }
}

/// <summary>Decorator: a lot that BECOMES Issued notifies "funds applied"; re-saves of an Issued lot (cash-out reservation, reversal compensation) send nothing.</summary>
public sealed class NotifyingOnRampLotLedger(IOnRampLotLedger inner, IMoneyEventNotifier notifier) : IOnRampLotLedger
{
    public Task<AZOAResult<OnRampLotClaim>> ClaimAsync(OnRampLot candidate, CancellationToken ct = default) => inner.ClaimAsync(candidate, ct);
    public Task<AZOAResult<OnRampLot?>> GetByIntentAsync(string intentId, CancellationToken ct = default) => inner.GetByIntentAsync(intentId, ct);
    public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListIssuedForUserAsync(Guid userId, CancellationToken ct = default) => inner.ListIssuedForUserAsync(userId, ct);
    public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListSoldSinceAsync(DateTimeOffset since, CancellationToken ct = default) => inner.ListSoldSinceAsync(since, ct);
    public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListNeedingOperatorAsync(int limit, CancellationToken ct = default) => inner.ListNeedingOperatorAsync(limit, ct);

    public async Task<AZOAResult<OnRampLot>> UpdateIfVersionAsync(OnRampLot row, long expectedVersion, CancellationToken ct = default)
        => await MoneyNotifyAfterSave.RunAsync(
            async () => (await inner.GetByIntentAsync(row.IntentId, ct)).Result,
            () => inner.UpdateIfVersionAsync(row, expectedVersion, ct), notifier, MoneyNotificationCopy.ForLot, ct);
}

/// <summary>Decorator: a payout that BECOMES Paid, Returned or Refused notifies once (webhook and reconcile worker both save here).</summary>
public sealed class NotifyingFiatPayoutLedger(IFiatPayoutLedger inner, IMoneyEventNotifier notifier) : IFiatPayoutLedger
{
    public Task<AZOAResult<FiatPayoutClaim>> ClaimAsync(FiatPayout candidate, CancellationToken ct = default) => inner.ClaimAsync(candidate, ct);
    public Task<AZOAResult<FiatPayoutKeyResolution>> VoidAsync(FiatPayoutRequestFence candidate, CancellationToken ct = default) => inner.VoidAsync(candidate, ct);
    public Task<AZOAResult<FiatPayout?>> GetAsync(string recordId, CancellationToken ct = default) => inner.GetAsync(recordId, ct);
    public Task<AZOAResult<FiatPayout?>> GetByTransferAsync(string transferId, CancellationToken ct = default) => inner.GetByTransferAsync(transferId, ct);
    public Task<AZOAResult<IReadOnlyList<FiatPayout>>> ListForUserAsync(Guid userId, int limit, CancellationToken ct = default) => inner.ListForUserAsync(userId, limit, ct);
    public Task<AZOAResult<IReadOnlyList<FiatPayout>>> ListCommittingForUserAsync(Guid userId, CancellationToken ct = default) => inner.ListCommittingForUserAsync(userId, ct);
    public Task<AZOAResult<IReadOnlyList<FiatPayout>>> ListBoardAsync(int limit, CancellationToken ct = default) => inner.ListBoardAsync(limit, ct);

    public async Task<AZOAResult<FiatPayout>> UpdateIfVersionAsync(FiatPayout row, long expectedVersion, CancellationToken ct = default)
        => await MoneyNotifyAfterSave.RunAsync(
            async () => (await inner.GetAsync(row.Id, ct)).Result,
            () => inner.UpdateIfVersionAsync(row, expectedVersion, ct), notifier, MoneyNotificationCopy.ForPayout, ct);
}

/// <summary>Decorator: a reversal that BECOMES Recovered or PartiallyRecovered notifies the clawback once.</summary>
public sealed class NotifyingFiatReversalLedger(IFiatReversalLedger inner, IMoneyEventNotifier notifier) : IFiatReversalLedger
{
    public Task<AZOAResult<FiatReversalClaim>> ClaimAsync(FiatReversal candidate, CancellationToken ct = default) => inner.ClaimAsync(candidate, ct);
    public Task<AZOAResult<FiatReversal?>> GetAsync(string recordId, CancellationToken ct = default) => inner.GetAsync(recordId, ct);
    public Task<AZOAResult<IReadOnlyList<FiatReversal>>> ListOpenAsync(int limit, CancellationToken ct = default) => inner.ListOpenAsync(limit, ct);
    public Task<AZOAResult<IReadOnlyList<FiatReversal>>> ListForUserAsync(Guid userId, int limit, CancellationToken ct = default) => inner.ListForUserAsync(userId, limit, ct);
    public Task<AZOAResult<bool>> HasActiveFlagAsync(Guid userId, CancellationToken ct = default) => inner.HasActiveFlagAsync(userId, ct);

    public async Task<AZOAResult<FiatReversal>> UpdateIfVersionAsync(FiatReversal row, long expectedVersion, CancellationToken ct = default)
        => await MoneyNotifyAfterSave.RunAsync(
            async () => (await inner.GetAsync(row.Id, ct)).Result,
            () => inner.UpdateIfVersionAsync(row, expectedVersion, ct), notifier, MoneyNotificationCopy.ForReversal, ct);
}
