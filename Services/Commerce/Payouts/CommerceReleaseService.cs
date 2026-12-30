// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Funds;

namespace AZOA.WebAPI.Services.Commerce.Payouts;

public sealed record CommerceReleaseResponse(string OrderId, int ReleasedCount, long ReleasedMinor);

/// <summary>Releases held earnings on an order once no open or succeeded refund blocks it (spec §3.4).</summary>
public sealed class CommerceReleaseService(ICommerceMoneyStore store, TenantFundsService fundsService)
{
    public const string OpenRefundBlocksReleaseCode = "open_refund_blocks_release";
    public const string OrderRefundedOrCanceledCode = "order_refunded_or_canceled";

    private static readonly HashSet<string> OpenRefundStatuses = new(StringComparer.Ordinal)
    {
        "requested",
        "awaiting_funds",
        "awaiting_credentials",
        "pending",
    };

    public async Task<AZOAResult<CommerceReleaseResponse>> ReleaseOrderEarningsAsync(
        string subProductId, string orderId, CancellationToken ct = default)
    {
        var order = await store.GetOrderAsync(orderId, ct);
        if (order is null || !string.Equals(order.SubProductId, subProductId, StringComparison.Ordinal))
            return AZOAResult<CommerceReleaseResponse>.FailureWithCode("Order not found.", AzoaErrorCodes.NotFound);

        var refunds = await store.ListRefundsByOrderAsync(order.Id, ct);
        if (order.Status is "refunded" or "canceled"
            || refunds.Any(r => string.Equals(r.Status, "succeeded", StringComparison.Ordinal)))
        {
            return AZOAResult<CommerceReleaseResponse>.FailureWithCode(
                "Earnings cannot be released because the order is refunded or canceled.",
                OrderRefundedOrCanceledCode);
        }

        if (refunds.Any(r => OpenRefundStatuses.Contains(r.Status)))
        {
            return AZOAResult<CommerceReleaseResponse>.FailureWithCode(
                "Earnings cannot be released while an open refund exists on the order.",
                OpenRefundBlocksReleaseCode);
        }

        var earnings = await store.ListEarningsByOrderAsync(order.Id, ct);
        var held = earnings.Where(e => string.Equals(e.Status, "held", StringComparison.Ordinal)).ToList();
        var canonicalOrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, order.Id);
        var canonicalBindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, order.BindingId);

        int releasedCount = 0;
        long totalReleased = 0;
        foreach (var earning in held)
        {
            if (!await store.TryUpdateEarningStatusAsync(earning.Id, "held", "releasable", ct))
                continue;
            var canonicalEarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earning.Id);
            await fundsService.AppendPayeeLedgerEventAsync(
                order.SubProductId,
                order.Environment,
                canonicalBindingId,
                "released",
                earning.PayeeId,
                canonicalEarningId,
                canonicalOrderId,
                earning.AmountMinor,
                $"released:{canonicalEarningId}",
                ct);
            releasedCount++;
            totalReleased += earning.AmountMinor;
        }

        return AZOAResult<CommerceReleaseResponse>.Success(
            new CommerceReleaseResponse(canonicalOrderId, releasedCount, totalReleased));
    }
}
