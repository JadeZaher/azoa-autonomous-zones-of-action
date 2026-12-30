// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Ledger;
using SurrealForge.Client.Idempotency;

namespace AZOA.WebAPI.Services.Commerce.Funds;

/// <summary>Manages <c>tenant_funds</c> authority rows and hash-chained, idempotent <c>tenant_funds_event</c> appends.</summary>
public sealed class TenantFundsService(ICommerceMoneyStore store, CommerceBalanceReader balanceReader, TimeProvider? clock = null)
{
    private const int MaxChainAppendAttempts = 8;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task EnsureInitializedAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default)
    {
        await store.EnsureTenantFundsAsync(new TenantFunds
        {
            Id = CommerceHashChain.NewKey(),
            SubProductId = subProductId,
            Environment = environment,
            BindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, bindingId),
            Version = 0,
            UpdatedAt = _clock.GetUtcNow(),
        }, ct);
    }

    public Task<TenantSubBalance> GetBalanceAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default)
        => balanceReader.ReadTenantSubBalanceAsync(subProductId, environment, bindingId, ct);

    /// <summary>Appends one hash-chained event idempotently on <c>(subProductId, environment, kind, providerRef)</c>.</summary>
    public async Task<bool> AppendEventAsync(
        string subProductId,
        string environment,
        string bindingId,
        string kind,
        long amountMinor,
        string providerRef,
        string sourceType = "card",
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subProductId);
        ArgumentException.ThrowIfNullOrWhiteSpace(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerRef);

        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, bindingId);
        for (var attempt = 1; attempt <= MaxChainAppendAttempts; attempt++)
        {
            var chain = await store.ListTenantFundsEventsByScopeAsync(subProductId, environment, sourceType, ct);
            if (chain.Any(evt =>
                    string.Equals(evt.Kind, kind, StringComparison.Ordinal)
                    && string.Equals(evt.StripeRef, providerRef, StringComparison.Ordinal)))
            {
                return false;
            }

            var last = chain.OrderBy(evt => evt.Sequence).LastOrDefault();
            var sequence = (last?.Sequence ?? 0) + 1;
            var prevHash = last?.Hash;
            var payload = $"{subProductId}|{environment}|{canonicalBinding}|{sourceType}|{sequence}|{kind}|{amountMinor}|{providerRef}";
            var hash = CommerceHashChain.Compute(prevHash, payload);

            var created = await SurrealTransientConflict.RetryOnConflictAsync(
                () => store.TryCreateTenantFundsEventAsync(new TenantFundsEvent
                {
                    Id = CommerceHashChain.NewKey(),
                    SubProductId = subProductId,
                    Environment = environment,
                    BindingId = canonicalBinding,
                    SourceType = sourceType,
                    Sequence = sequence,
                    Kind = kind,
                    AmountMinor = amountMinor,
                    StripeRef = providerRef,
                    PrevHash = prevHash,
                    Hash = hash,
                    CreatedAt = _clock.GetUtcNow(),
                }, ct), ct);
            if (created)
                return true;
        }

        throw new InvalidOperationException(
            $"Failed to append tenant_funds_event '{kind}' ({providerRef}) for {subProductId}/{environment} after {MaxChainAppendAttempts} hash-chain attempts.");
    }

    /// <summary>Appends a hash-chained payee ledger event idempotently on <c>(subProductId, environment, idempotencyKey)</c>.</summary>
    public async Task<bool> AppendPayeeLedgerEventAsync(
        string subProductId,
        string environment,
        string bindingId,
        string kind,
        string? payeeId,
        string? earningId,
        string? orderId,
        long amountMinor,
        string idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subProductId);
        ArgumentException.ThrowIfNullOrWhiteSpace(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, bindingId);
        var canonicalPayee = payeeId is null ? null : CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, payeeId);
        var canonicalEarning = earningId is null ? null : CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earningId);
        var canonicalOrder = orderId is null ? null : CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, orderId);

        for (var attempt = 1; attempt <= MaxChainAppendAttempts; attempt++)
        {
            var chain = await store.ListLedgerEventsByScopeAsync(subProductId, environment, ct);
            if (chain.Any(evt => string.Equals(evt.IdempotencyKey, idempotencyKey, StringComparison.Ordinal)))
                return false;

            var last = chain.OrderBy(evt => evt.Sequence).LastOrDefault();
            var sequence = (last?.Sequence ?? 0) + 1;
            var prevHash = last?.Hash;
            var payload = $"{subProductId}|{environment}|{canonicalBinding}|{sequence}|{kind}|{canonicalPayee}|{canonicalEarning}|{canonicalOrder}|{amountMinor}|{idempotencyKey}";
            var hash = CommerceHashChain.Compute(prevHash, payload);

            var created = await SurrealTransientConflict.RetryOnConflictAsync(
                () => store.TryCreateLedgerEventAsync(new CommerceLedgerEvent
                {
                    Id = CommerceHashChain.NewKey(),
                    SubProductId = subProductId,
                    Environment = environment,
                    BindingId = canonicalBinding,
                    Sequence = sequence,
                    Kind = kind,
                    PayeeId = canonicalPayee,
                    EarningId = canonicalEarning,
                    OrderId = canonicalOrder,
                    AmountMinor = amountMinor,
                    IdempotencyKey = idempotencyKey,
                    PrevHash = prevHash,
                    Hash = hash,
                    CreatedAt = _clock.GetUtcNow(),
                }, ct), ct);
            if (created)
                return true;
        }

        throw new InvalidOperationException(
            $"Failed to append commerce_ledger_event '{kind}' ({idempotencyKey}) for {subProductId}/{environment} after {MaxChainAppendAttempts} hash-chain attempts.");
    }
}
