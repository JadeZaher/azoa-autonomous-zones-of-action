// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Commerce;

/// <summary>SurrealDB implementation of <see cref="ICommerceMoneyStore"/> over the committed commerce schemas.</summary>
public sealed class SurrealCommerceMoneyStore(ISurrealExecutor executor) : ICommerceMoneyStore
{
    private readonly ISurrealExecutor _executor = executor ?? throw new ArgumentNullException(nameof(executor));

    // ── Sub-products, bindings, policies ────────────────────────────────────

    public async Task<SubProductState?> GetSubProductAsync(string subProductId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<SubProductState>(
            SurrealQuery<SubProductState>.From()
                .Where(row => row.SubProductId == subProductId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<IReadOnlyList<SubProductState>> ListSubProductsAsync(CancellationToken ct = default)
        => (await _executor.QueryAsync<SubProductState>(SurrealQuery<SubProductState>.From(), ct)).ToList();

    public async Task<IReadOnlyList<SubProductState>> ListAllSubProductsAsync(int limit = 200, CancellationToken ct = default)
        => (await _executor.QueryAsync<SubProductState>(
            SurrealQuery<SubProductState>.From().Limit(Math.Clamp(limit, 1, 1000)), ct)).ToList();

    public async Task UpsertSubProductAsync(SubProductState row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(SubProductState.SchemaNameConst, row.Id);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(SurrealWriter.Upsert(row), ct), ct);
        response.EnsureAllOk();
    }

    public Task<bool> TryCreateSubProductAsync(SubProductState row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(SubProductState.SchemaNameConst, row.Id);
        return TryCreateInternalAsync(row, ct);
    }

    public async Task<bool> TryUpdateSubProductAsync(SubProductState row, long expectedVersion, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(SubProductState.SchemaNameConst, row.Id);
        var query = SurrealWriter.UpdateOnly<SubProductState>(key)
            .Where(r => r.Version == expectedVersion)
            .Set(r => r.State, row.State)
            .Set(r => r.ActivePolicyVersion, row.ActivePolicyVersion)
            .Set(r => r.IdentityTenantId, row.IdentityTenantId)
            .Set(r => r.Capabilities, row.Capabilities)
            .Set(r => r.Switches, row.Switches)
            .Set(r => r.Circuit, row.Circuit)
            .Set(r => r.Version, expectedVersion + 1)
            .Set(r => r.UpdatedAt, row.UpdatedAt)
            .Build();
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(query, ct), ct);
        response.EnsureAllOk();
        return response.GetValues<SubProductState>(0).Count == 1;
    }

    public Task<CommerceCredentialBinding?> GetBindingAsync(string bindingId, CancellationToken ct = default)
        => _executor.QuerySingleAsync<CommerceCredentialBinding>(
            SurrealQuery<CommerceCredentialBinding>.Key(CommerceRecordIds.KeyOf(CommerceCredentialBinding.SchemaNameConst, bindingId)), ct);

    public async Task<IReadOnlyList<CommerceCredentialBinding>> ListBindingsBySubProductAsync(string subProductId, CancellationToken ct = default)
        => (await _executor.QueryAsync<CommerceCredentialBinding>(
            SurrealQuery<CommerceCredentialBinding>.From().Where(row => row.SubProductId == subProductId), ct)).ToList();

    public async Task<IReadOnlyList<CommerceCredentialBinding>> ListAllBindingsAsync(CancellationToken ct = default)
        => (await _executor.QueryAsync<CommerceCredentialBinding>(SurrealQuery<CommerceCredentialBinding>.From(), ct)).ToList();

    public async Task CreateBindingAsync(CommerceCredentialBinding row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceCredentialBinding.SchemaNameConst, row.Id);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    public async Task<CommercePolicy?> GetLatestPolicyAsync(string subProductId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommercePolicy>(
            SurrealQuery<CommercePolicy>.From().Where(row => row.SubProductId == subProductId), ct);
        return rows.OrderByDescending(row => row.PolicyVersion).FirstOrDefault();
    }

    public async Task<CommercePolicy?> GetPolicyVersionAsync(string subProductId, long version, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommercePolicy>(
            SurrealQuery<CommercePolicy>.From()
                .Where(row => row.SubProductId == subProductId && row.PolicyVersion == version)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task CreatePolicyAsync(CommercePolicy row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommercePolicy.SchemaNameConst, row.Id);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    // ── Tenant funds & events ───────────────────────────────────────────────

    public async Task<TenantFunds?> GetTenantFundsAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default)
    {
        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, bindingId);
        var rows = await _executor.QueryAsync<TenantFunds>(
            SurrealQuery<TenantFunds>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment && row.BindingId == canonicalBinding)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task EnsureTenantFundsAsync(TenantFunds row, CancellationToken ct = default)
    {
        var existing = await GetTenantFundsAsync(row.SubProductId, row.Environment, row.BindingId, ct);
        if (existing is not null)
            return;
        row.Id = CommerceRecordIds.KeyOf(TenantFunds.SchemaNameConst, row.Id);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        await TryCreateInternalAsync(row, ct);
    }

    public async Task<bool> TryBumpTenantFundsVersionAsync(
        string subProductId, string environment, string bindingId, long expectedVersion, DateTimeOffset updatedAt, CancellationToken ct = default)
    {
        var existing = await GetTenantFundsAsync(subProductId, environment, bindingId, ct);
        if (existing is null || existing.Version != expectedVersion)
            return false;
        var key = CommerceRecordIds.KeyOf(TenantFunds.SchemaNameConst, existing.Id);
        var query = SurrealWriter.UpdateOnly<TenantFunds>(key)
            .Where(row => row.Version == expectedVersion)
            .Set(row => row.Version, expectedVersion + 1)
            .Set(row => row.UpdatedAt, updatedAt)
            .Build();
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(query, ct), ct);
        response.EnsureAllOk();
        return response.GetValues<TenantFunds>(0).Count == 1;
    }

    public async Task<IReadOnlyList<TenantFundsEvent>> ListTenantFundsEventsAsync(
        string subProductId, string environment, string bindingId, CancellationToken ct = default)
    {
        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, bindingId);
        var rows = await _executor.QueryAsync<TenantFundsEvent>(
            SurrealQuery<TenantFundsEvent>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment && row.BindingId == canonicalBinding), ct);
        return rows.OrderBy(row => row.Sequence).ToList();
    }

    public async Task<IReadOnlyList<TenantFundsEvent>> ListTenantFundsEventsByScopeAsync(
        string subProductId, string environment, string sourceType, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<TenantFundsEvent>(
            SurrealQuery<TenantFundsEvent>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment && row.SourceType == sourceType), ct);
        return rows.OrderBy(row => row.Sequence).ToList();
    }

    public Task<bool> TryCreateTenantFundsEventAsync(TenantFundsEvent row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(TenantFundsEvent.SchemaNameConst, row.Id);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        return TryCreateInternalAsync(row, ct);
    }

    // ── Payees ──────────────────────────────────────────────────────────────

    public Task<CommercePayee?> GetPayeeAsync(string payeeId, CancellationToken ct = default)
        => _executor.QuerySingleAsync<CommercePayee>(
            SurrealQuery<CommercePayee>.Key(CommerceRecordIds.KeyOf(CommercePayee.SchemaNameConst, payeeId)), ct);

    public Task<CommerceConnectedAccount?> GetConnectedAccountAsync(string connectedAccountId, CancellationToken ct = default)
        => _executor.QuerySingleAsync<CommerceConnectedAccount>(
            SurrealQuery<CommerceConnectedAccount>.Key(CommerceRecordIds.KeyOf(CommerceConnectedAccount.SchemaNameConst, connectedAccountId)), ct);

    public async Task<IReadOnlyList<CommercePayee>> ListPayeesBySubProductAsync(string subProductId, CancellationToken ct = default)
        => (await _executor.QueryAsync<CommercePayee>(
            SurrealQuery<CommercePayee>.From().Where(row => row.SubProductId == subProductId), ct)).ToList();

    public async Task<IReadOnlyList<CommercePayee>> ListPayeesByScopeAsync(
        string subProductId, string environment, int limit = 500, CancellationToken ct = default)
        => (await _executor.QueryAsync<CommercePayee>(
            SurrealQuery<CommercePayee>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment)
                .Limit(Math.Clamp(limit, 1, 1000)), ct)).ToList();

    public async Task<IReadOnlyList<CommercePayee>> ListAllPayeesAsync(CancellationToken ct = default)
        => (await _executor.QueryAsync<CommercePayee>(SurrealQuery<CommercePayee>.From(), ct)).ToList();

    public async Task UpdatePayeeStatusAsync(string payeeId, string status, long expectedVersion, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommercePayee.SchemaNameConst, payeeId);
        var query = SurrealWriter.UpdateOnly<CommercePayee>(key)
            .Where(row => row.Version == expectedVersion)
            .Set(row => row.Status, status)
            .Set(row => row.Version, expectedVersion + 1)
            .Build();
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(query, ct), ct);
        response.EnsureAllOk();
        EnsureAffectedOne<CommercePayee>(response, key);
    }

    // ── Orders, lines, claims, payments ─────────────────────────────────────

    public Task<CommerceOrder?> GetOrderAsync(string orderId, CancellationToken ct = default)
        => _executor.QuerySingleAsync<CommerceOrder>(
            SurrealQuery<CommerceOrder>.Key(CommerceRecordIds.KeyOf(CommerceOrder.SchemaNameConst, orderId)), ct);

    public async Task<CommerceOrder?> FindOrderByRequestKeyAsync(string subProductId, string environment, string requestKey, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommerceOrder>(
            SurrealQuery<CommerceOrder>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment && row.RequestKey == requestKey)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<IReadOnlyList<CommerceOrder>> ListOrdersBySubProductAsync(string subProductId, CancellationToken ct = default)
        => (await _executor.QueryAsync<CommerceOrder>(
            SurrealQuery<CommerceOrder>.From().Where(row => row.SubProductId == subProductId), ct)).ToList();

    public async Task<IReadOnlyList<CommerceOrder>> ListAllOrdersAsync(CancellationToken ct = default)
        => (await _executor.QueryAsync<CommerceOrder>(SurrealQuery<CommerceOrder>.From(), ct)).ToList();

    public async Task CreateOrderAsync(CommerceOrder row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceOrder.SchemaNameConst, row.Id);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    public async Task UpdateOrderStatusAsync(string orderId, string status, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommerceOrder.SchemaNameConst, orderId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await GetOrderAsync(key, ct)
                ?? throw new InvalidOperationException($"CommerceOrder:{key} not found.");
            var query = SurrealWriter.UpdateOnly<CommerceOrder>(key)
                .Where(row => row.Version == existing.Version)
                .Set(row => row.Status, status)
                .Set(row => row.Version, existing.Version + 1)
                .Build();
            return await _executor.ExecuteAsync(query, ct);
        }, ct);
        response.EnsureAllOk();
        EnsureAffectedOne<CommerceOrder>(response, key);
    }

    public async Task CreateOrderLineAsync(CommerceOrderLine row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceOrderLine.SchemaNameConst, row.Id);
        row.OrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, row.OrderId);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null)
            row.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
        if (row.AttributedPayeeId is not null)
            row.AttributedPayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.AttributedPayeeId);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    public async Task<IReadOnlyList<CommerceOrderLine>> ListOrderLinesAsync(string orderId, CancellationToken ct = default)
    {
        var canonicalOrder = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderId);
        var rows = await _executor.QueryAsync<CommerceOrderLine>(
            SurrealQuery<CommerceOrderLine>.From().Where(row => row.OrderId == canonicalOrder), ct);
        return rows.OrderBy(row => row.LineNo).ToList();
    }

    public async Task<CommercePaymentClaim?> GetClaimByOrderAsync(string orderId, CancellationToken ct = default)
    {
        var canonicalOrder = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderId);
        var rows = await _executor.QueryAsync<CommercePaymentClaim>(
            SurrealQuery<CommercePaymentClaim>.From().Where(row => row.OrderId == canonicalOrder).Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<CommercePaymentClaim?> FindClaimByCheckoutSessionAsync(
        string environment, string stripeAccountId, string sessionId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommercePaymentClaim>(
            SurrealQuery<CommercePaymentClaim>.From()
                .Where(row => row.Environment == environment
                    && row.StripeAccountId == stripeAccountId
                    && row.StripeCheckoutSessionId == sessionId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<CommercePaymentClaim?> FindClaimByPaymentIntentAsync(
        string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommercePaymentClaim>(
            SurrealQuery<CommercePaymentClaim>.From()
                .Where(row => row.Environment == environment
                    && row.StripeAccountId == stripeAccountId
                    && row.StripePaymentIntentId == paymentIntentId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task CreatePaymentClaimAsync(CommercePaymentClaim row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommercePaymentClaim.SchemaNameConst, row.Id);
        row.OrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, row.OrderId);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    public async Task UpdatePaymentClaimAsync(
        string claimId, string status, string? checkoutSessionId, string? paymentIntentId, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommercePaymentClaim.SchemaNameConst, claimId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await _executor.QuerySingleAsync<CommercePaymentClaim>(SurrealQuery<CommercePaymentClaim>.Key(key), ct)
                ?? throw new InvalidOperationException($"CommercePaymentClaim:{key} not found.");
            var builder = SurrealWriter.UpdateOnly<CommercePaymentClaim>(key)
                .Where(row => row.Version == existing.Version)
                .Set(row => row.Status, status)
                .Set(row => row.Version, existing.Version + 1);
            if (checkoutSessionId is not null)
                builder = builder.Set(row => row.StripeCheckoutSessionId, checkoutSessionId);
            if (paymentIntentId is not null)
                builder = builder.Set(row => row.StripePaymentIntentId, paymentIntentId);
            return await _executor.ExecuteAsync(builder.Build(), ct);
        }, ct);
        response.EnsureAllOk();
        EnsureAffectedOne<CommercePaymentClaim>(response, key);
    }

    public async Task<CommercePayment?> FindPaymentByOrderAsync(string orderId, CancellationToken ct = default)
    {
        var canonicalOrder = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderId);
        var rows = await _executor.QueryAsync<CommercePayment>(
            SurrealQuery<CommercePayment>.From().Where(row => row.OrderId == canonicalOrder).Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<CommercePayment?> FindPaymentByIntentAsync(
        string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommercePayment>(
            SurrealQuery<CommercePayment>.From()
                .Where(row => row.Environment == environment
                    && row.StripeAccountId == stripeAccountId
                    && row.StripePaymentIntentId == paymentIntentId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public Task<bool> TryCreatePaymentAsync(CommercePayment row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommercePayment.SchemaNameConst, row.Id);
        row.OrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, row.OrderId);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        return TryCreateInternalAsync(row, ct);
    }

    public async Task UpdatePaymentStatusAsync(string paymentId, string status, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommercePayment.SchemaNameConst, paymentId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await _executor.QuerySingleAsync<CommercePayment>(SurrealQuery<CommercePayment>.Key(key), ct)
                ?? throw new InvalidOperationException($"CommercePayment:{key} not found.");
            var query = SurrealWriter.UpdateOnly<CommercePayment>(key)
                .Where(row => row.Version == existing.Version)
                .Set(row => row.Status, status)
                .Set(row => row.Version, existing.Version + 1)
                .Build();
            return await _executor.ExecuteAsync(query, ct);
        }, ct);
        response.EnsureAllOk();
        EnsureAffectedOne<CommercePayment>(response, key);
    }

    // ── Allocations, earnings, payee ledger ─────────────────────────────────

    public async Task CreateAllocationAsync(CommerceAllocation row, CancellationToken ct = default)
    {
        NormalizeAllocation(row);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(SurrealWriter.Create(row), ct), ct);
        response.EnsureAllOk();
    }

    public Task<bool> TryCreateAllocationAsync(CommerceAllocation row, CancellationToken ct = default)
    {
        NormalizeAllocation(row);
        return TryCreateInternalAsync(row, ct);
    }

    private static void NormalizeAllocation(CommerceAllocation row)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceAllocation.SchemaNameConst, row.Id);
        row.OrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, row.OrderId);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.OrderLineId is not null)
            row.OrderLineId = CommerceRecordIds.Canonical(CommerceOrderLine.SchemaNameConst, row.OrderLineId);
        if (row.PayeeId is not null)
            row.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
    }

    public async Task<CommerceEarning?> GetEarningByAllocationAsync(string allocationId, CancellationToken ct = default)
    {
        var canonicalAlloc = CommerceRecordIds.Canonical(CommerceAllocation.SchemaNameConst, allocationId);
        var rows = await _executor.QueryAsync<CommerceEarning>(
            SurrealQuery<CommerceEarning>.From().Where(row => row.AllocationId == canonicalAlloc).Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<IReadOnlyList<CommerceEarning>> ListEarningsByOrderAsync(string orderId, CancellationToken ct = default)
    {
        var canonicalOrder = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderId);
        return (await _executor.QueryAsync<CommerceEarning>(
            SurrealQuery<CommerceEarning>.From().Where(row => row.OrderId == canonicalOrder), ct)).ToList();
    }

    public async Task<IReadOnlyList<CommerceEarning>> ListEarningsByScopeAndStatusAsync(
        string subProductId, string environment, string bindingId, string status, CancellationToken ct = default)
    {
        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, bindingId);
        return (await _executor.QueryAsync<CommerceEarning>(
            SurrealQuery<CommerceEarning>.From()
                .Where(row => row.SubProductId == subProductId
                    && row.Environment == environment
                    && row.BindingId == canonicalBinding
                    && row.Status == status), ct)).ToList();
    }

    public async Task<IReadOnlyList<CommerceEarning>> ListEarningsByPayeeAsync(string payeeId, CancellationToken ct = default)
    {
        var canonicalPayee = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, payeeId);
        return (await _executor.QueryAsync<CommerceEarning>(
            SurrealQuery<CommerceEarning>.From().Where(row => row.PayeeId == canonicalPayee), ct)).ToList();
    }

    public async Task CreateEarningAsync(CommerceEarning row, CancellationToken ct = default)
    {
        NormalizeEarning(row);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(SurrealWriter.Create(row), ct), ct);
        response.EnsureAllOk();
    }

    public Task<bool> TryCreateEarningAsync(CommerceEarning row, CancellationToken ct = default)
    {
        NormalizeEarning(row);
        return TryCreateInternalAsync(row, ct);
    }

    private static void NormalizeEarning(CommerceEarning row)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceEarning.SchemaNameConst, row.Id);
        row.AllocationId = CommerceRecordIds.Canonical(CommerceAllocation.SchemaNameConst, row.AllocationId);
        row.OrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, row.OrderId);
        row.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
    }

    public async Task UpdateEarningStatusAsync(string earningId, string status, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommerceEarning.SchemaNameConst, earningId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await _executor.QuerySingleAsync<CommerceEarning>(SurrealQuery<CommerceEarning>.Key(key), ct)
                ?? throw new InvalidOperationException($"CommerceEarning:{key} not found.");
            var query = SurrealWriter.UpdateOnly<CommerceEarning>(key)
                .Where(row => row.Version == existing.Version)
                .Set(row => row.Status, status)
                .Set(row => row.Version, existing.Version + 1)
                .Build();
            return await _executor.ExecuteAsync(query, ct);
        }, ct);
        response.EnsureAllOk();
        EnsureAffectedOne<CommerceEarning>(response, key);
    }

    public async Task<bool> TryUpdateEarningStatusAsync(string earningId, string expectedStatus, string newStatus, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommerceEarning.SchemaNameConst, earningId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await _executor.QuerySingleAsync<CommerceEarning>(SurrealQuery<CommerceEarning>.Key(key), ct);
            if (existing is null || !string.Equals(existing.Status, expectedStatus, StringComparison.Ordinal))
                return null;
            var query = SurrealWriter.UpdateOnly<CommerceEarning>(key)
                .Where(row => row.Version == existing.Version && row.Status == expectedStatus)
                .Set(row => row.Status, newStatus)
                .Set(row => row.Version, existing.Version + 1)
                .Build();
            return await _executor.ExecuteAsync(query, ct);
        }, ct);
        if (response is null)
            return false;
        response.EnsureAllOk();
        return response.GetValues<CommerceEarning>(0).Count == 1;
    }

    public async Task<IReadOnlyList<CommerceLedgerEvent>> ListLedgerEventsByScopeAsync(
        string subProductId, string environment, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommerceLedgerEvent>(
            SurrealQuery<CommerceLedgerEvent>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment), ct);
        return rows.OrderBy(row => row.Sequence).ToList();
    }

    public async Task<IReadOnlyList<CommerceLedgerEvent>> ListLedgerEventsByPayeeAsync(string payeeId, CancellationToken ct = default)
    {
        var canonicalPayee = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, payeeId);
        var rows = await _executor.QueryAsync<CommerceLedgerEvent>(
            SurrealQuery<CommerceLedgerEvent>.From().Where(row => row.PayeeId == canonicalPayee), ct);
        return rows.OrderBy(row => row.Sequence).ToList();
    }

    public Task<bool> TryCreateLedgerEventAsync(CommerceLedgerEvent row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceLedgerEvent.SchemaNameConst, row.Id);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null)
            row.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
        if (row.EarningId is not null)
            row.EarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, row.EarningId);
        if (row.OrderId is not null)
            row.OrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, row.OrderId);
        return TryCreateInternalAsync(row, ct);
    }

    // ── Refunds ─────────────────────────────────────────────────────────────

    public Task<CommerceRefund?> GetRefundAsync(string refundId, CancellationToken ct = default)
        => _executor.QuerySingleAsync<CommerceRefund>(
            SurrealQuery<CommerceRefund>.Key(CommerceRecordIds.KeyOf(CommerceRefund.SchemaNameConst, refundId)), ct);

    public async Task<CommerceRefund?> FindRefundByRequestKeyAsync(string orderId, string requestKey, CancellationToken ct = default)
    {
        var canonicalOrder = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderId);
        var rows = await _executor.QueryAsync<CommerceRefund>(
            SurrealQuery<CommerceRefund>.From()
                .Where(row => row.OrderId == canonicalOrder && row.RequestKey == requestKey)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<IReadOnlyList<CommerceRefund>> ListRefundsByOrderAsync(string orderId, CancellationToken ct = default)
    {
        var canonicalOrder = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderId);
        return (await _executor.QueryAsync<CommerceRefund>(
            SurrealQuery<CommerceRefund>.From().Where(row => row.OrderId == canonicalOrder), ct)).ToList();
    }

    public async Task CreateRefundAsync(CommerceRefund row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceRefund.SchemaNameConst, row.Id);
        row.OrderId = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, row.OrderId);
        row.PaymentId = CommerceRecordIds.Canonical(CommercePayment.SchemaNameConst, row.PaymentId);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    public async Task UpdateRefundAsync(string refundId, string status, string? stripeRefundId, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommerceRefund.SchemaNameConst, refundId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await GetRefundAsync(key, ct)
                ?? throw new InvalidOperationException($"CommerceRefund:{key} not found.");
            var builder = SurrealWriter.UpdateOnly<CommerceRefund>(key)
                .Where(row => row.Version == existing.Version)
                .Set(row => row.Status, status)
                .Set(row => row.Version, existing.Version + 1);
            if (stripeRefundId is not null)
                builder = builder.Set(row => row.StripeRefundId, stripeRefundId);
            return await _executor.ExecuteAsync(builder.Build(), ct);
        }, ct);
        response.EnsureAllOk();
        EnsureAffectedOne<CommerceRefund>(response, key);
    }

    // ── Payouts ─────────────────────────────────────────────────────────────

    public async Task CreatePayoutBatchAsync(PayoutBatch row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(PayoutBatch.SchemaNameConst, row.Id);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    public async Task UpdatePayoutBatchStatusAsync(string batchId, string status, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(PayoutBatch.SchemaNameConst, batchId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await _executor.QuerySingleAsync<PayoutBatch>(SurrealQuery<PayoutBatch>.Key(key), ct)
                ?? throw new InvalidOperationException($"PayoutBatch:{key} not found.");
            var query = SurrealWriter.UpdateOnly<PayoutBatch>(key)
                .Where(row => row.Version == existing.Version)
                .Set(row => row.Status, status)
                .Set(row => row.Version, existing.Version + 1)
                .Build();
            return await _executor.ExecuteAsync(query, ct);
        }, ct);
        response.EnsureAllOk();
        EnsureAffectedOne<PayoutBatch>(response, key);
    }

    public async Task CreatePayoutBatchPartAsync(PayoutBatchPart row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(PayoutBatchPart.SchemaNameConst, row.Id);
        row.BatchId = CommerceRecordIds.Canonical(PayoutBatch.SchemaNameConst, row.BatchId);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    public async Task UpdatePayoutBatchPartStatusAsync(string partId, string status, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(PayoutBatchPart.SchemaNameConst, partId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await _executor.QuerySingleAsync<PayoutBatchPart>(SurrealQuery<PayoutBatchPart>.Key(key), ct)
                ?? throw new InvalidOperationException($"PayoutBatchPart:{key} not found.");
            var query = SurrealWriter.UpdateOnly<PayoutBatchPart>(key)
                .Where(row => row.Version == existing.Version)
                .Set(row => row.Status, status)
                .Set(row => row.Version, existing.Version + 1)
                .Build();
            return await _executor.ExecuteAsync(query, ct);
        }, ct);
        response.EnsureAllOk();
        EnsureAffectedOne<PayoutBatchPart>(response, key);
    }

    public async Task<IReadOnlyList<PayoutInstruction>> ListPayoutInstructionsByScopeAsync(
        string subProductId, string environment, string bindingId, CancellationToken ct = default)
    {
        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, bindingId);
        return (await _executor.QueryAsync<PayoutInstruction>(
            SurrealQuery<PayoutInstruction>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment && row.BindingId == canonicalBinding), ct)).ToList();
    }

    public async Task<IReadOnlyList<PayoutInstruction>> ListPayoutInstructionsByPayeeAsync(string payeeId, CancellationToken ct = default)
    {
        var canonicalPayee = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, payeeId);
        return (await _executor.QueryAsync<PayoutInstruction>(
            SurrealQuery<PayoutInstruction>.From().Where(row => row.PayeeId == canonicalPayee), ct)).ToList();
    }

    public async Task<IReadOnlyList<PayoutInstruction>> ListAllPayoutInstructionsAsync(CancellationToken ct = default)
        => (await _executor.QueryAsync<PayoutInstruction>(SurrealQuery<PayoutInstruction>.From(), ct)).ToList();

    public async Task CreatePayoutInstructionAsync(PayoutInstruction row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(PayoutInstruction.SchemaNameConst, row.Id);
        row.PartId = CommerceRecordIds.Canonical(PayoutBatchPart.SchemaNameConst, row.PartId);
        row.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        var response = await _executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    public async Task UpdatePayoutInstructionAsync(
        string instructionId, string status, string? stripeTransferId, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(PayoutInstruction.SchemaNameConst, instructionId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
        {
            var existing = await _executor.QuerySingleAsync<PayoutInstruction>(SurrealQuery<PayoutInstruction>.Key(key), ct)
                ?? throw new InvalidOperationException($"PayoutInstruction:{key} not found.");
            var builder = SurrealWriter.UpdateOnly<PayoutInstruction>(key)
                .Where(row => row.Version == existing.Version)
                .Set(row => row.Status, status)
                .Set(row => row.Version, existing.Version + 1);
            if (stripeTransferId is not null)
                builder = builder.Set(row => row.StripeTransferId, stripeTransferId);
            return await _executor.ExecuteAsync(builder.Build(), ct);
        }, ct);
        response.EnsureAllOk();
        EnsureAffectedOne<PayoutInstruction>(response, key);
    }

    // ── Holds (manual-capture escrow) ───────────────────────────────────────

    public Task<CommerceHold?> GetHoldAsync(string holdId, CancellationToken ct = default)
        => _executor.QuerySingleAsync<CommerceHold>(
            SurrealQuery<CommerceHold>.Key(CommerceRecordIds.KeyOf(CommerceHold.SchemaNameConst, holdId)), ct);

    public async Task<CommerceHold?> FindHoldByPaymentIntentAsync(
        string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommerceHold>(
            SurrealQuery<CommerceHold>.From()
                .Where(row => row.Environment == environment && row.StripeAccountId == stripeAccountId && row.PaymentIntentId == paymentIntentId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<CommerceHold?> FindHoldByExternalRefAsync(
        string brokerId, string subProductId, string environment, string externalReferenceId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommerceHold>(
            SurrealQuery<CommerceHold>.From()
                .Where(row => row.BrokerId == brokerId && row.SubProductId == subProductId && row.Environment == environment && row.ExternalReferenceId == externalReferenceId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CommerceHold>> ListHoldsByScopeAsync(
        string subProductId, string environment, int limit = 200, CancellationToken ct = default)
        => (await _executor.QueryAsync<CommerceHold>(
            SurrealQuery<CommerceHold>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment)
                .Limit(Math.Clamp(limit, 1, 1000)), ct)).ToList();

    public async Task<bool> ExistsHoldByPaymentIntentIdAsync(
        string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            return false;
        var query = SurrealQuery.Of(
                "SELECT VALUE payment_intent_id FROM commerce_hold WHERE environment = $_env AND stripe_account_id = $_acct AND payment_intent_id = $_pi LIMIT 1")
            .WithParam("_env", environment)
            .WithParam("_acct", stripeAccountId)
            .WithParam("_pi", paymentIntentId);
        return (await _executor.QueryAsync<string>(query, ct)).Any();
    }

    public Task<bool> TryCreateHoldAsync(CommerceHold row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceHold.SchemaNameConst, row.Id);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null)
            row.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
        return TryCreateInternalAsync(row, ct);
    }

    public async Task<bool> TryUpdateHoldAsync(CommerceHold row, long expectedVersion, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommerceHold.SchemaNameConst, row.Id);
        var payee = row.PayeeId is null ? null : CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
        var query = SurrealWriter.UpdateOnly<CommerceHold>(key)
            .Where(r => r.Version == expectedVersion)
            .Set(r => r.ChargeId, row.ChargeId)
            .Set(r => r.CustomerId, row.CustomerId)
            .Set(r => r.CapturedMinor, row.CapturedMinor)
            .Set(r => r.RefundedMinor, row.RefundedMinor)
            .Set(r => r.TransferredMinor, row.TransferredMinor)
            .Set(r => r.Status, row.Status)
            .Set(r => r.PayeeId, payee)
            .Set(r => r.HolonId, row.HolonId)
            .Set(r => r.TransferGroup, row.TransferGroup)
            .Set(r => r.LastError, row.LastError)
            .Set(r => r.ExpiresAt, row.ExpiresAt)
            .Set(r => r.UpdatedAt, row.UpdatedAt)
            .Set(r => r.Version, expectedVersion + 1)
            .Build();
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(query, ct), ct);
        response.EnsureAllOk();
        return response.GetValues<CommerceHold>(0).Count == 1;
    }

    // ── Subscriptions ───────────────────────────────────────────────────────

    public Task<CommerceSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct = default)
        => _executor.QuerySingleAsync<CommerceSubscription>(
            SurrealQuery<CommerceSubscription>.Key(CommerceRecordIds.KeyOf(CommerceSubscription.SchemaNameConst, subscriptionId)), ct);

    public async Task<CommerceSubscription?> FindSubscriptionByStripeIdAsync(
        string environment, string stripeAccountId, string stripeSubscriptionId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommerceSubscription>(
            SurrealQuery<CommerceSubscription>.From()
                .Where(row => row.Environment == environment && row.StripeAccountId == stripeAccountId && row.StripeSubscriptionId == stripeSubscriptionId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<CommerceSubscription?> FindSubscriptionByCheckoutSessionAsync(
        string environment, string stripeAccountId, string stripeCheckoutSessionId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommerceSubscription>(
            SurrealQuery<CommerceSubscription>.From()
                .Where(row => row.Environment == environment && row.StripeAccountId == stripeAccountId && row.StripeCheckoutSessionId == stripeCheckoutSessionId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<CommerceSubscription?> FindSubscriptionByExternalRefAsync(
        string brokerId, string subProductId, string environment, string externalReferenceId, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommerceSubscription>(
            SurrealQuery<CommerceSubscription>.From()
                .Where(row => row.BrokerId == brokerId && row.SubProductId == subProductId && row.Environment == environment && row.ExternalReferenceId == externalReferenceId)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CommerceSubscription>> ListSubscriptionsByScopeAsync(
        string subProductId, string environment, int limit = 200, CancellationToken ct = default)
        => (await _executor.QueryAsync<CommerceSubscription>(
            SurrealQuery<CommerceSubscription>.From()
                .Where(row => row.SubProductId == subProductId && row.Environment == environment)
                .Limit(Math.Clamp(limit, 1, 1000)), ct)).ToList();

    public async Task<bool> ExistsSubscriptionByCheckoutSessionIdAsync(
        string environment, string stripeAccountId, string stripeCheckoutSessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeCheckoutSessionId))
            return false;
        var query = SurrealQuery.Of(
                "SELECT VALUE stripe_checkout_session_id FROM commerce_subscription WHERE environment = $_env AND stripe_account_id = $_acct AND stripe_checkout_session_id = $_cs LIMIT 1")
            .WithParam("_env", environment)
            .WithParam("_acct", stripeAccountId)
            .WithParam("_cs", stripeCheckoutSessionId);
        return (await _executor.QueryAsync<string>(query, ct)).Any();
    }

    public async Task<bool> ExistsSubscriptionByStripeIdAsync(
        string environment, string stripeAccountId, string stripeSubscriptionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stripeSubscriptionId))
            return false;
        var query = SurrealQuery.Of(
                "SELECT VALUE stripe_subscription_id FROM commerce_subscription WHERE environment = $_env AND stripe_account_id = $_acct AND stripe_subscription_id = $_sub LIMIT 1")
            .WithParam("_env", environment)
            .WithParam("_acct", stripeAccountId)
            .WithParam("_sub", stripeSubscriptionId);
        return (await _executor.QueryAsync<string>(query, ct)).Any();
    }

    public Task<bool> TryCreateSubscriptionAsync(CommerceSubscription row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceSubscription.SchemaNameConst, row.Id);
        row.BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null)
            row.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
        return TryCreateInternalAsync(row, ct);
    }

    public async Task<bool> TryUpdateSubscriptionAsync(CommerceSubscription row, long expectedVersion, CancellationToken ct = default)
    {
        var key = CommerceRecordIds.KeyOf(CommerceSubscription.SchemaNameConst, row.Id);
        var payee = row.PayeeId is null ? null : CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, row.PayeeId);
        var query = SurrealWriter.UpdateOnly<CommerceSubscription>(key)
            .Where(r => r.Version == expectedVersion)
            .Set(r => r.StripeSubscriptionId, row.StripeSubscriptionId)
            .Set(r => r.StripeCheckoutSessionId, row.StripeCheckoutSessionId)
            .Set(r => r.StripeCustomerId, row.StripeCustomerId)
            .Set(r => r.PriceId, row.PriceId)
            .Set(r => r.Status, row.Status)
            .Set(r => r.AmountMinor, row.AmountMinor)
            .Set(r => r.Currency, row.Currency)
            .Set(r => r.PayeeId, payee)
            .Set(r => r.CancelAtPeriodEnd, row.CancelAtPeriodEnd)
            .Set(r => r.CurrentPeriodEnd, row.CurrentPeriodEnd)
            .Set(r => r.HolonId, row.HolonId)
            .Set(r => r.LastError, row.LastError)
            .Set(r => r.UpdatedAt, row.UpdatedAt)
            .Set(r => r.Version, expectedVersion + 1)
            .Build();
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(query, ct), ct);
        response.EnsureAllOk();
        return response.GetValues<CommerceSubscription>(0).Count == 1;
    }

    // ── Holon projection links ──────────────────────────────────────────────

    public async Task<CommerceHolonLink?> GetHolonLinkByEntityAsync(
        string entityKind, string entityId, string environment, CancellationToken ct = default)
    {
        var rows = await _executor.QueryAsync<CommerceHolonLink>(
            SurrealQuery<CommerceHolonLink>.From()
                .Where(row => row.EntityKind == entityKind && row.EntityId == entityId && row.Environment == environment)
                .Limit(1), ct);
        return rows.FirstOrDefault();
    }

    public async Task<IReadOnlyList<CommerceHolonLink>> ListHolonLinksByHolonAsync(string holonId, CancellationToken ct = default)
    {
        var canonicalHolon = CommerceRecordIds.Canonical(Persistence.SurrealDb.Models.Holon.SchemaNameConst, holonId);
        return (await _executor.QueryAsync<CommerceHolonLink>(
            SurrealQuery<CommerceHolonLink>.From()
                .Where(row => row.HolonId == canonicalHolon), ct)).ToList();
    }

    public async Task UpsertHolonLinkAsync(CommerceHolonLink row, CancellationToken ct = default)
    {
        row.Id = CommerceRecordIds.KeyOf(CommerceHolonLink.SchemaNameConst, row.Id);
        row.HolonId = CommerceRecordIds.Canonical(Persistence.SurrealDb.Models.Holon.SchemaNameConst, row.HolonId);
        if (row.ParentHolonId is not null)
            row.ParentHolonId = CommerceRecordIds.Canonical(Persistence.SurrealDb.Models.Holon.SchemaNameConst, row.ParentHolonId);
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => _executor.ExecuteAsync(SurrealWriter.Upsert(row), ct), ct);
        response.EnsureAllOk();
    }

    // ── Foreign object quarantine ───────────────────────────────────────────

    public async Task<IReadOnlyList<StripeForeignObject>> ListForeignObjectsAsync(CancellationToken ct = default)
        => (await _executor.QueryAsync<StripeForeignObject>(SurrealQuery<StripeForeignObject>.From(), ct)).ToList();

    private static void EnsureAffectedOne<T>(SurrealResponse response, string key) where T : class, ISurrealRecord, new()
    {
        if (response.GetValues<T>(0).Count != 1)
            throw new InvalidOperationException($"CAS conflict updating {typeof(T).Name}:{key} (expected 1 affected row).");
    }

    private async Task<bool> TryCreateInternalAsync<T>(T row, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        try
        {
            var response = await SurrealTransientConflict.RetryOnConflictAsync(
                () => _executor.ExecuteAsync(SurrealWriter.Create(row), ct), ct);
            response.EnsureAllOk();
            return true;
        }
        catch (SurrealStatementException ex) when (SurrealIdempotencyLedger.IsUniqueViolation(ex.Message))
        {
            return false;
        }
    }
}
