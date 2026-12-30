// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Commerce.Payees;

/// <summary>SurrealDB implementation of <see cref="ICommercePayeeStore"/> over typed query/writer primitives.</summary>
public sealed class SurrealCommercePayeeStore(ISurrealExecutor executor) : ICommercePayeeStore
{
    public async Task<SubProductState?> GetSubProductStateAsync(string subProductId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subProductId)) return null;
        var rows = await executor.QueryAsync<SubProductState>(
            SurrealQuery<SubProductState>.From()
                .Where(row => row.SubProductId == subProductId)
                .Limit(1), ct);
        return rows?.FirstOrDefault();
    }

    public Task<CommercePayee?> GetPayeeAsync(string payeeId, CancellationToken ct = default)
    {
        var key = CommercePayeeId.PayeeKeyOf(payeeId);
        if (key is null) return Task.FromResult<CommercePayee?>(null);
        return executor.QuerySingleAsync<CommercePayee>(SurrealQuery<CommercePayee>.Key(key), ct);
    }

    public async Task<CommercePayee?> FindPayeeByBindingSubjectKindAsync(
        string bindingId, string subject, string kind, CancellationToken ct = default)
    {
        var bindingKey = CommerceBindingId.KeyOf(bindingId);
        if (bindingKey is null) return null;

        var deterministicKey = CommercePayeeId.DeterministicPayeeKey(bindingKey, subject, kind);
        var direct = await executor.QuerySingleAsync<CommercePayee>(SurrealQuery<CommercePayee>.Key(deterministicKey), ct);
        if (direct is not null) return direct;

        var canonicalBinding = CommerceBindingId.Canonical(bindingKey);
        var rows = await executor.QueryAsync<CommercePayee>(
            SurrealQuery<CommercePayee>.From()
                .Where(row => row.BindingId == canonicalBinding && row.Subject == subject && row.Kind == kind)
                .Limit(1), ct);
        return rows?.FirstOrDefault();
    }

    public async Task<IReadOnlyList<CommercePayee>> ListPayeesByConnectedAccountAsync(
        string connectedAccountId, CancellationToken ct = default)
    {
        var key = CommercePayeeId.ConnectedAccountKeyOf(connectedAccountId);
        if (key is null) return [];

        var canonicalAccountId = CommercePayeeId.CanonicalConnectedAccount(key);
        var rows = await executor.QueryAsync<CommercePayee>(
            SurrealQuery<CommercePayee>.From()
                .Where(row => row.ConnectedAccountId == canonicalAccountId)
                .Limit(500), ct);
        return rows?.ToList() ?? [];
    }

    public Task<bool> TryCreatePayeeAsync(CommercePayee payee, CancellationToken ct = default)
        => TryCreateAsync(payee, ct);

    public async Task<bool> ActivatePayeeAsync(
        string payeeId, string connectedAccountId, DateTimeOffset acceptedAt, CancellationToken ct = default)
    {
        var key = CommercePayeeId.PayeeKeyOf(payeeId);
        var accountKey = CommercePayeeId.ConnectedAccountKeyOf(connectedAccountId);
        if (key is null || accountKey is null) return false;

        var existing = await GetPayeeAsync(key, ct);
        if (existing is null || !string.Equals(existing.Status, "invited", StringComparison.Ordinal))
            return false;

        string? canonicalAccountId = CommercePayeeId.CanonicalConnectedAccount(accountKey);
        var query = SurrealWriter.UpdateOnly<CommercePayee>(key)
            .Where(row => row.Status == "invited" && row.Version == existing.Version)
            .Set(row => row.ConnectedAccountId, canonicalAccountId)
            .Set(row => row.Status, "active")
            .Set(row => row.AcceptedAt, (DateTimeOffset?)acceptedAt)
            .Set(row => row.Version, existing.Version + 1)
            .Build();
        return await AffectedOneAsync<CommercePayee>(query, ct);
    }

    public Task<CommerceConnectedAccount?> GetConnectedAccountAsync(string connectedAccountId, CancellationToken ct = default)
    {
        var key = CommercePayeeId.ConnectedAccountKeyOf(connectedAccountId);
        if (key is null) return Task.FromResult<CommerceConnectedAccount?>(null);
        return executor.QuerySingleAsync<CommerceConnectedAccount>(SurrealQuery<CommerceConnectedAccount>.Key(key), ct);
    }

    public async Task<CommerceConnectedAccount?> FindConnectedAccountBySubjectAsync(
        string environment, string platformAccountId, string subject, CancellationToken ct = default)
    {
        var deterministicKey = CommercePayeeId.DeterministicConnectedAccountKey(environment, platformAccountId, subject);
        var direct = await executor.QuerySingleAsync<CommerceConnectedAccount>(SurrealQuery<CommerceConnectedAccount>.Key(deterministicKey), ct);
        if (direct is not null) return direct;

        var rows = await executor.QueryAsync<CommerceConnectedAccount>(
            SurrealQuery<CommerceConnectedAccount>.From()
                .Where(row => row.Environment == environment && row.PlatformAccountId == platformAccountId && row.Subject == subject)
                .Limit(1), ct);
        return rows?.FirstOrDefault();
    }

    public async Task<CommerceConnectedAccount?> FindConnectedAccountByStripeIdAsync(
        string environment, string platformAccountId, string stripeAccountId, CancellationToken ct = default)
    {
        var rows = await executor.QueryAsync<CommerceConnectedAccount>(
            SurrealQuery<CommerceConnectedAccount>.From()
                .Where(row => row.Environment == environment && row.PlatformAccountId == platformAccountId && row.StripeAccountId == stripeAccountId)
                .Limit(1), ct);
        return rows?.FirstOrDefault();
    }

    public Task<bool> TryCreateConnectedAccountAsync(CommerceConnectedAccount account, CancellationToken ct = default)
        => TryCreateAsync(account, ct);

    public async Task<bool> UpdateConnectedAccountCapabilityStatusAsync(
        string connectedAccountId, string capabilityStatus, CancellationToken ct = default)
    {
        var key = CommercePayeeId.ConnectedAccountKeyOf(connectedAccountId);
        if (key is null) return false;

        var existing = await GetConnectedAccountAsync(key, ct);
        if (existing is null || string.IsNullOrEmpty(existing.StripeAccountId))
            return false;

        var query = SurrealWriter.UpdateOnly<CommerceConnectedAccount>(key)
            .Where(row => row.StripeAccountId != "" && row.Version == existing.Version)
            .Set(row => row.CapabilityStatus, capabilityStatus)
            .Set(row => row.Version, existing.Version + 1)
            .Build();
        return await AffectedOneAsync<CommerceConnectedAccount>(query, ct);
    }

    private async Task<bool> TryCreateAsync<T>(T row, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        try
        {
            var response = await SurrealTransientConflict.RetryOnConflictAsync(
                () => executor.ExecuteAsync(SurrealWriter.Create(row), ct), ct);
            response.EnsureAllOk();
            return true;
        }
        catch (SurrealStatementException ex) when (SurrealIdempotencyLedger.IsUniqueViolation(ex.Message))
        {
            return false;
        }
    }

    private async Task<bool> AffectedOneAsync<T>(SurrealQuery query, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        var response = await SurrealTransientConflict.RetryOnConflictAsync(
            () => executor.ExecuteAsync(query, ct), ct);
        response.EnsureAllOk();
        return response.GetValues<T>(0).Count == 1;
    }
}
