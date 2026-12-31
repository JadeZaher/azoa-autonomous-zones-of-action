// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

namespace AZOA.WebAPI.Services.Commerce;

/// <summary>Persistence seam for the commerce money engine, registration, and project tracking.</summary>
public interface ICommerceMoneyStore
{
    // Sub-products, bindings, policies
    Task<SubProductState?> GetSubProductAsync(string subProductId, CancellationToken ct = default);
    Task<IReadOnlyList<SubProductState>> ListSubProductsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SubProductState>> ListAllSubProductsAsync(int limit = 200, CancellationToken ct = default);
    Task UpsertSubProductAsync(SubProductState row, CancellationToken ct = default);
    Task<bool> TryCreateSubProductAsync(SubProductState row, CancellationToken ct = default);
    Task<bool> TryUpdateSubProductAsync(SubProductState row, long expectedVersion, CancellationToken ct = default);

    Task<CommerceCredentialBinding?> GetBindingAsync(string bindingId, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceCredentialBinding>> ListBindingsBySubProductAsync(string subProductId, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceCredentialBinding>> ListAllBindingsAsync(CancellationToken ct = default);
    Task CreateBindingAsync(CommerceCredentialBinding row, CancellationToken ct = default);

    Task<CommercePolicy?> GetLatestPolicyAsync(string subProductId, CancellationToken ct = default);
    Task<CommercePolicy?> GetPolicyVersionAsync(string subProductId, long version, CancellationToken ct = default);
    Task CreatePolicyAsync(CommercePolicy row, CancellationToken ct = default);

    // Tenant funds & events
    Task<TenantFunds?> GetTenantFundsAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default);
    Task EnsureTenantFundsAsync(TenantFunds row, CancellationToken ct = default);
    Task<bool> TryBumpTenantFundsVersionAsync(string subProductId, string environment, string bindingId, long expectedVersion, DateTimeOffset updatedAt, CancellationToken ct = default);
    Task<IReadOnlyList<TenantFundsEvent>> ListTenantFundsEventsAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default);
    Task<IReadOnlyList<TenantFundsEvent>> ListTenantFundsEventsByScopeAsync(string subProductId, string environment, string sourceType, CancellationToken ct = default);
    Task<bool> TryCreateTenantFundsEventAsync(TenantFundsEvent row, CancellationToken ct = default);

    // Payees & connected accounts
    Task<CommercePayee?> GetPayeeAsync(string payeeId, CancellationToken ct = default);
    Task<CommerceConnectedAccount?> GetConnectedAccountAsync(string connectedAccountId, CancellationToken ct = default);
    Task<IReadOnlyList<CommercePayee>> ListPayeesBySubProductAsync(string subProductId, CancellationToken ct = default);
    Task<IReadOnlyList<CommercePayee>> ListPayeesByScopeAsync(string subProductId, string environment, int limit = 500, CancellationToken ct = default);
    Task<IReadOnlyList<CommercePayee>> ListAllPayeesAsync(CancellationToken ct = default);
    Task UpdatePayeeStatusAsync(string payeeId, string status, long expectedVersion, CancellationToken ct = default);

    // Orders, lines, claims, payments
    Task<CommerceOrder?> GetOrderAsync(string orderId, CancellationToken ct = default);
    Task<CommerceOrder?> FindOrderByRequestKeyAsync(string subProductId, string environment, string requestKey, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceOrder>> ListOrdersBySubProductAsync(string subProductId, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceOrder>> ListAllOrdersAsync(CancellationToken ct = default);
    Task CreateOrderAsync(CommerceOrder row, CancellationToken ct = default);
    Task UpdateOrderStatusAsync(string orderId, string status, CancellationToken ct = default);

    Task CreateOrderLineAsync(CommerceOrderLine row, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceOrderLine>> ListOrderLinesAsync(string orderId, CancellationToken ct = default);

    Task<CommercePaymentClaim?> GetClaimByOrderAsync(string orderId, CancellationToken ct = default);
    Task<CommercePaymentClaim?> FindClaimByCheckoutSessionAsync(string environment, string stripeAccountId, string sessionId, CancellationToken ct = default);
    Task<CommercePaymentClaim?> FindClaimByPaymentIntentAsync(string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default);
    Task CreatePaymentClaimAsync(CommercePaymentClaim row, CancellationToken ct = default);
    Task UpdatePaymentClaimAsync(string claimId, string status, string? checkoutSessionId, string? paymentIntentId, CancellationToken ct = default);

    Task<CommercePayment?> FindPaymentByOrderAsync(string orderId, CancellationToken ct = default);
    Task<CommercePayment?> FindPaymentByIntentAsync(string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default);
    Task<bool> TryCreatePaymentAsync(CommercePayment row, CancellationToken ct = default);
    Task UpdatePaymentStatusAsync(string paymentId, string status, CancellationToken ct = default);

    // Allocations, earnings, payee ledger
    Task CreateAllocationAsync(CommerceAllocation row, CancellationToken ct = default);
    Task<bool> TryCreateAllocationAsync(CommerceAllocation row, CancellationToken ct = default);
    Task<CommerceEarning?> GetEarningByAllocationAsync(string allocationId, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceEarning>> ListEarningsByOrderAsync(string orderId, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceEarning>> ListEarningsByScopeAndStatusAsync(string subProductId, string environment, string bindingId, string status, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceEarning>> ListEarningsByPayeeAsync(string payeeId, CancellationToken ct = default);
    Task CreateEarningAsync(CommerceEarning row, CancellationToken ct = default);
    Task<bool> TryCreateEarningAsync(CommerceEarning row, CancellationToken ct = default);
    Task UpdateEarningStatusAsync(string earningId, string status, CancellationToken ct = default);
    Task<bool> TryUpdateEarningStatusAsync(string earningId, string expectedStatus, string newStatus, CancellationToken ct = default);

    Task<IReadOnlyList<CommerceLedgerEvent>> ListLedgerEventsByScopeAsync(string subProductId, string environment, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceLedgerEvent>> ListLedgerEventsByPayeeAsync(string payeeId, CancellationToken ct = default);
    Task<bool> TryCreateLedgerEventAsync(CommerceLedgerEvent row, CancellationToken ct = default);

    // Refunds
    Task<CommerceRefund?> GetRefundAsync(string refundId, CancellationToken ct = default);
    Task<CommerceRefund?> FindRefundByRequestKeyAsync(string orderId, string requestKey, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceRefund>> ListRefundsByOrderAsync(string orderId, CancellationToken ct = default);
    Task CreateRefundAsync(CommerceRefund row, CancellationToken ct = default);
    Task UpdateRefundAsync(string refundId, string status, string? stripeRefundId, CancellationToken ct = default);

    // Payouts
    Task CreatePayoutBatchAsync(PayoutBatch row, CancellationToken ct = default);
    Task UpdatePayoutBatchStatusAsync(string batchId, string status, CancellationToken ct = default);
    Task CreatePayoutBatchPartAsync(PayoutBatchPart row, CancellationToken ct = default);
    Task UpdatePayoutBatchPartStatusAsync(string partId, string status, CancellationToken ct = default);
    Task<IReadOnlyList<PayoutInstruction>> ListPayoutInstructionsByScopeAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default);
    Task<IReadOnlyList<PayoutInstruction>> ListPayoutInstructionsByPayeeAsync(string payeeId, CancellationToken ct = default);
    Task<IReadOnlyList<PayoutInstruction>> ListAllPayoutInstructionsAsync(CancellationToken ct = default);
    Task CreatePayoutInstructionAsync(PayoutInstruction row, CancellationToken ct = default);
    Task UpdatePayoutInstructionAsync(string instructionId, string status, string? stripeTransferId, CancellationToken ct = default);

    // Holds (manual-capture escrow)
    Task<CommerceHold?> GetHoldAsync(string holdId, CancellationToken ct = default);
    Task<CommerceHold?> FindHoldByPaymentIntentAsync(string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default);
    Task<CommerceHold?> FindHoldByExternalRefAsync(string brokerId, string subProductId, string environment, string externalReferenceId, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceHold>> ListHoldsByScopeAsync(string subProductId, string environment, int limit = 200, CancellationToken ct = default);
    Task<bool> ExistsHoldByPaymentIntentIdAsync(string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default);
    Task<bool> TryCreateHoldAsync(CommerceHold row, CancellationToken ct = default);
    Task<bool> TryUpdateHoldAsync(CommerceHold row, long expectedVersion, CancellationToken ct = default);

    // Subscriptions
    Task<CommerceSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct = default);
    Task<CommerceSubscription?> FindSubscriptionByStripeIdAsync(string environment, string stripeAccountId, string stripeSubscriptionId, CancellationToken ct = default);
    Task<CommerceSubscription?> FindSubscriptionByCheckoutSessionAsync(string environment, string stripeAccountId, string stripeCheckoutSessionId, CancellationToken ct = default);
    Task<CommerceSubscription?> FindSubscriptionByExternalRefAsync(string brokerId, string subProductId, string environment, string externalReferenceId, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceSubscription>> ListSubscriptionsByScopeAsync(string subProductId, string environment, int limit = 200, CancellationToken ct = default);
    Task<bool> ExistsSubscriptionByCheckoutSessionIdAsync(string environment, string stripeAccountId, string stripeCheckoutSessionId, CancellationToken ct = default);
    Task<bool> ExistsSubscriptionByStripeIdAsync(string environment, string stripeAccountId, string stripeSubscriptionId, CancellationToken ct = default);
    Task<bool> TryCreateSubscriptionAsync(CommerceSubscription row, CancellationToken ct = default);
    Task<bool> TryUpdateSubscriptionAsync(CommerceSubscription row, long expectedVersion, CancellationToken ct = default);

    // Holon projection links
    Task<CommerceHolonLink?> GetHolonLinkByEntityAsync(string entityKind, string entityId, string environment, CancellationToken ct = default);
    Task<IReadOnlyList<CommerceHolonLink>> ListHolonLinksByHolonAsync(string holonId, CancellationToken ct = default);
    Task UpsertHolonLinkAsync(CommerceHolonLink row, CancellationToken ct = default);

    // Foreign object quarantine
    Task<IReadOnlyList<StripeForeignObject>> ListForeignObjectsAsync(CancellationToken ct = default);
}

/// <summary>Canonical record-id helpers for commerce SCHEMAFULL record links.</summary>
public static class CommerceRecordIds
{
    public static string Canonical(string table, string idOrKey)
    {
        if (string.IsNullOrWhiteSpace(idOrKey))
            throw new ArgumentException("Record id cannot be empty.", nameof(idOrKey));
        var trimmed = idOrKey.Trim().Trim('⟨', '⟩', '`');
        var prefix = table + ":";
        return trimmed.StartsWith(prefix, StringComparison.Ordinal) ? trimmed : prefix + trimmed;
    }

    public static string KeyOf(string table, string idOrKey)
    {
        if (string.IsNullOrWhiteSpace(idOrKey))
            throw new ArgumentException("Record id cannot be empty.", nameof(idOrKey));
        var trimmed = idOrKey.Trim().Trim('⟨', '⟩', '`');
        var prefix = table + ":";
        return trimmed.StartsWith(prefix, StringComparison.Ordinal) ? trimmed[prefix.Length..] : trimmed;
    }
}
