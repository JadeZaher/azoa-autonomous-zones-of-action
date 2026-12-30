// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.Commerce.Ledger;

/// <summary>Sub-balance of one (sub-product, environment, binding) computed solely from <c>tenant_funds_event</c> rows (I3).</summary>
public sealed record TenantSubBalance(
    long ClearedMinor,
    long PendingMinor,
    long ReservedMinor,
    long ReversalShortfallMinor,
    long AvailableToSendMinor);

/// <summary>Balance of one payee computed solely from <c>commerce_earning</c> and <c>commerce_ledger_event</c> rows (I3).</summary>
public sealed record PayeeBalance(
    long AccruedMinor,
    long HeldMinor,
    long ReleasableMinor,
    long InstructedMinor,
    long PaidMinor,
    long ReversedMinor,
    long ReversalShortfallMinor);

/// <summary>The single balance reader for commerce funds and payee balances (spec §9.11, I3).</summary>
public sealed class CommerceBalanceReader(ICommerceMoneyStore store)
{
    public async Task<TenantSubBalance> ReadTenantSubBalanceAsync(
        string subProductId, string environment, string bindingId, CancellationToken ct = default)
    {
        var events = await store.ListTenantFundsEventsAsync(subProductId, environment, bindingId, ct);
        long cleared = 0;
        long pending = 0;
        long reserved = 0;
        long reversalShortfall = 0;

        foreach (var evt in events)
        {
            var magnitude = Math.Abs(evt.AmountMinor);
            switch (evt.Kind)
            {
                case "charge_available":
                case "dispute_reinstated":
                case "dispute_fee_returned":
                case "reversal_in":
                case "refund_failed_return":
                case "setoff_credit":
                case "setoff_reversal_credit":
                    cleared += magnitude;
                    break;

                case "charge_pending":
                    pending += magnitude;
                    break;

                case "processor_fee":
                case "refund":
                case "refund_advance":
                case "dispute_withdrawn":
                case "dispute_fee":
                case "transfer_out":
                case "setoff_debit":
                case "setoff_reversal_debit":
                case "connect_reserve":
                case "connect_collection":
                case "tax_liability":
                case "tax_liability_tenant":
                case "refund_advance_repaid":
                    cleared -= magnitude;
                    break;

                case "reversal_shortfall":
                    reversalShortfall += magnitude;
                    break;

                case "reserve_hold":
                    reserved += magnitude;
                    break;

                case "reserve_release":
                    reserved = Math.Max(0, reserved - magnitude);
                    break;

                case "rounding_residue":
                case "operator_adjust":
                    cleared += evt.AmountMinor;
                    break;
            }
        }

        var availableToSend = cleared - reserved;
        return new TenantSubBalance(cleared, pending, reserved, reversalShortfall, availableToSend);
    }

    public async Task<PayeeBalance> ReadPayeeBalanceAsync(string payeeId, CancellationToken ct = default)
    {
        var earnings = await store.ListEarningsByPayeeAsync(payeeId, ct);
        var events = await store.ListLedgerEventsByPayeeAsync(payeeId, ct);

        long accrued = 0;
        long held = 0;
        long releasable = 0;
        long instructed = 0;
        long paid = 0;
        long reversed = 0;

        foreach (var earning in earnings)
        {
            switch (earning.Status)
            {
                case "accrued":
                    accrued += earning.AmountMinor;
                    break;
                case "held":
                    held += earning.AmountMinor;
                    break;
                case "releasable":
                    releasable += earning.AmountMinor;
                    break;
                case "instructed":
                    instructed += earning.AmountMinor;
                    break;
                case "paid":
                    paid += earning.AmountMinor;
                    break;
                case "reversed":
                    reversed += earning.AmountMinor;
                    break;
            }
        }

        var reversalShortfall = events
            .Where(evt => string.Equals(evt.Kind, "reversal_shortfall", StringComparison.Ordinal))
            .Sum(evt => Math.Abs(evt.AmountMinor));

        return new PayeeBalance(accrued, held, releasable, instructed, paid, reversed, reversalShortfall);
    }
}
