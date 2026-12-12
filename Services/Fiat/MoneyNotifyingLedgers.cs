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

    public static MoneyNotification? ForLot(OnRampLot lot)
        => lot.Status == OnRampLotStatuses.Issued && TryReadUser(lot.SubjectUserId, out var user)
            ? new(user, $"topup-applied:{lot.Id}", "money.funds_applied", "Funds added",
                $"Your {FormatMoney(lot.FiatMinorUnits, lot.CurrencyCode)} top-up was applied to your account.", "/wallet")
            : null;

    public static MoneyNotification? ForPayout(FiatPayout payout)
    {
        if (!TryReadUser(payout.SubjectUserId, out var user)) return null;
        var amount = FormatMoney(payout.AmountMinorUnits, payout.CurrencyCode);
        return payout.Status switch
        {
            FiatPayoutStatuses.Paid => new(user, $"payout-paid:{payout.Id}", "money.payout_paid", "Payout sent",
                $"Your {amount} payout was paid to your bank.", "/wallet"),
            FiatPayoutStatuses.Returned or FiatPayoutStatuses.Refused or FiatPayoutStatuses.NeedsOperator =>
                new(user, $"payout-failed:{payout.Id}:{payout.Status}", "money.payout_failed", "Payout failed",
                    $"Your {amount} payout did not go through. We are reviewing it; no action is needed yet.", "/wallet"),
            _ => null,
        };
    }

    public static MoneyNotification? ForReversal(FiatReversal reversal)
    {
        if (reversal.Status is not (FiatReversalStatuses.Recovered or FiatReversalStatuses.PartiallyRecovered)
            || !TryReadUser(reversal.SubjectUserId, out var user)) return null;
        var what = reversal.Kind == FiatReversalKinds.Dispute ? "dispute" : "refund";
        return new(user, $"reversal-clawback:{reversal.Id}:{reversal.Status}", "money.clawback_applied", "Funds reclaimed",
            $"A {what} of {FormatMoney(reversal.AmountMinorUnits, reversal.CurrencyCode)} was applied, and the matching funds were taken back from your account.", "/wallet");
    }
}

/// <summary>Notifies after a saved write; a notifier problem can never change the write's result.</summary>
internal static class MoneyNotifyAfterSave
{
    public static async Task<AZOAResult<T>> RunAsync<T>(
        AZOAResult<T> saved, IMoneyEventNotifier notifier, Func<T, MoneyNotification?> build, CancellationToken ct)
    {
        try
        {
            if (!saved.IsError && saved.Result is { } row && build(row) is { } notification)
                await notifier.NotifyAsync(notification, ct);
        }
        catch (Exception) { /* money is already saved; the notifier logs its own failures */ }
        return saved;
    }
}

/// <summary>Decorator: a lot saved as Issued notifies "funds applied" (the single seam every settlement save passes).</summary>
public sealed class NotifyingOnRampLotLedger(IOnRampLotLedger inner, IMoneyEventNotifier notifier) : IOnRampLotLedger
{
    public Task<AZOAResult<OnRampLotClaim>> ClaimAsync(OnRampLot candidate, CancellationToken ct = default) => inner.ClaimAsync(candidate, ct);
    public Task<AZOAResult<OnRampLot?>> GetByIntentAsync(string intentId, CancellationToken ct = default) => inner.GetByIntentAsync(intentId, ct);
    public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListIssuedForUserAsync(Guid userId, CancellationToken ct = default) => inner.ListIssuedForUserAsync(userId, ct);
    public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListSoldSinceAsync(DateTimeOffset since, CancellationToken ct = default) => inner.ListSoldSinceAsync(since, ct);
    public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListNeedingOperatorAsync(int limit, CancellationToken ct = default) => inner.ListNeedingOperatorAsync(limit, ct);

    public async Task<AZOAResult<OnRampLot>> UpdateIfVersionAsync(OnRampLot row, long expectedVersion, CancellationToken ct = default)
        => await MoneyNotifyAfterSave.RunAsync(await inner.UpdateIfVersionAsync(row, expectedVersion, ct), notifier, MoneyNotificationCopy.ForLot, ct);
}

/// <summary>Decorator: a payout saved Paid, Returned, Refused or NeedsOperator notifies once (webhook and reconcile worker both save here).</summary>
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
        => await MoneyNotifyAfterSave.RunAsync(await inner.UpdateIfVersionAsync(row, expectedVersion, ct), notifier, MoneyNotificationCopy.ForPayout, ct);
}

/// <summary>Decorator: a reversal saved Recovered or PartiallyRecovered notifies the clawback.</summary>
public sealed class NotifyingFiatReversalLedger(IFiatReversalLedger inner, IMoneyEventNotifier notifier) : IFiatReversalLedger
{
    public Task<AZOAResult<FiatReversalClaim>> ClaimAsync(FiatReversal candidate, CancellationToken ct = default) => inner.ClaimAsync(candidate, ct);
    public Task<AZOAResult<FiatReversal?>> GetAsync(string recordId, CancellationToken ct = default) => inner.GetAsync(recordId, ct);
    public Task<AZOAResult<IReadOnlyList<FiatReversal>>> ListOpenAsync(int limit, CancellationToken ct = default) => inner.ListOpenAsync(limit, ct);
    public Task<AZOAResult<IReadOnlyList<FiatReversal>>> ListForUserAsync(Guid userId, int limit, CancellationToken ct = default) => inner.ListForUserAsync(userId, limit, ct);
    public Task<AZOAResult<bool>> HasActiveFlagAsync(Guid userId, CancellationToken ct = default) => inner.HasActiveFlagAsync(userId, ct);

    public async Task<AZOAResult<FiatReversal>> UpdateIfVersionAsync(FiatReversal row, long expectedVersion, CancellationToken ct = default)
        => await MoneyNotifyAfterSave.RunAsync(await inner.UpdateIfVersionAsync(row, expectedVersion, ct), notifier, MoneyNotificationCopy.ForReversal, ct);
}
