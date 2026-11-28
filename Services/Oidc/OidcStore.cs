using AZOA.WebAPI.Models.Oidc;
using Microsoft.Extensions.Caching.Memory;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>Typed persistence for every OIDC and membership table (single-record CAS, no raw SurrealQL).</summary>
public interface IOidcStore
{
    Task<OidcClient?> GetClientAsync(string clientId, CancellationToken ct);
    Task<IReadOnlyList<OidcClient>> ListClientsAsync(CancellationToken ct);

    /// <summary>Active clients only, via the <c>status</c> index (CORS preflight path).</summary>
    Task<IReadOnlyList<OidcClient>> ListActiveClientsAsync(CancellationToken ct);
    Task<IReadOnlyList<OidcClient>> ListClientsByTenantAsync(string tenantId, CancellationToken ct);
    /// <summary>False when the client id already exists.</summary>
    Task<bool> CreateClientAsync(OidcClient client, CancellationToken ct);
    /// <summary>CAS active to retired; false when already retired or absent.</summary>
    Task<bool> RetireClientAsync(string clientId, DateTimeOffset now, CancellationToken ct);
    Task<bool> IsRetiredAsync(string value, CancellationToken ct);
    Task AddRetiredAsync(string value, DateTimeOffset now, CancellationToken ct);

    Task CreatePendingAsync(OidcPendingRequest request, CancellationToken ct);
    Task<OidcPendingRequest?> GetPendingAsync(string id, CancellationToken ct);
    /// <summary>Single-use delete; true only for the caller that removed the row.</summary>
    Task<bool> TryDeletePendingAsync(string id, CancellationToken ct);

    /// <summary>Deletes pending authorize/end-session rows whose lifetime ended, in bounded batches; returns how many were removed.</summary>
    Task<int> SweepExpiredPendingAsync(DateTimeOffset now, CancellationToken ct, int batchSize = 200, int maxBatches = 25);

    /// <summary>Single-use CAS: true for exactly one caller per pending request (the one account it may create).</summary>
    Task<bool> TryClaimSignupAsync(string id, CancellationToken ct);

    Task CreateCodeAsync(OidcAuthorizationCode code, CancellationToken ct);
    Task<OidcAuthorizationCode?> GetCodeAsync(string codeId, CancellationToken ct);
    /// <summary>Single-use CAS on <c>consumed_at = NONE AND expires_at &gt; now</c>; true for exactly one caller.</summary>
    Task<bool> TryConsumeCodeAsync(string codeId, DateTimeOffset now, CancellationToken ct);
    Task SetAccessJtiAsync(string codeId, string jti, CancellationToken ct);
    Task RevokeCodeAsync(string codeId, DateTimeOffset now, CancellationToken ct);
    Task<bool> IsAccessJtiRevokedAsync(string jti, CancellationToken ct);
    Task RevokeAccessForUserClientAsync(string userId, string clientId, DateTimeOffset now, CancellationToken ct);

    Task<OidcPairwiseSubject> GetOrCreatePairwiseAsync(OidcPairwiseSubject candidate, CancellationToken ct);
    Task<OidcPairwiseSubject?> GetPairwiseBySubAsync(string clientId, string sub, CancellationToken ct);

    Task<OidcClientConsent?> GetConsentAsync(string userId, string clientId, CancellationToken ct);
    Task UpsertConsentAsync(OidcClientConsent consent, CancellationToken ct);
    Task RevokeConsentAsync(string userId, string clientId, DateTimeOffset now, CancellationToken ct);

    Task<IReadOnlyList<OidcSigningKey>> ListKeysAsync(string purpose, CancellationToken ct);
    Task CreateKeyAsync(OidcSigningKey key, CancellationToken ct);
    /// <summary>CAS on the key's current state.</summary>
    Task<bool> TryTransitionKeyAsync(string kid, string from, string to, DateTimeOffset now, DateTimeOffset? retireAfter, CancellationToken ct);

    Task<OidcEmailProof?> GetEmailProofAsync(string userId, CancellationToken ct);
    Task UpsertEmailProofAsync(OidcEmailProof proof, CancellationToken ct);

    /// <summary>CAS <c>pending_attempts</c> from <paramref name="observed"/> to +1; true for exactly one concurrent caller per value.</summary>
    Task<bool> TryClaimEmailProofAttemptAsync(string userId, long observed, CancellationToken ct);

    Task<TenantProfile?> GetProfileAsync(string tenantId, CancellationToken ct);
    Task<TenantMembership?> GetMembershipAsync(string tenantId, string userId, CancellationToken ct);
    Task UpsertMembershipAsync(TenantMembership membership, CancellationToken ct);
    Task<IReadOnlyList<TenantMembership>> ListMembershipsByUserAsync(string userId, CancellationToken ct);
    Task<IReadOnlyList<TenantMembership>> ListMembershipsByTenantAsync(string tenantId, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class SurrealOidcStore(ISurrealExecutor executor, IMemoryCache cache) : IOidcStore
{
    /// <inheritdoc/>
    public Task<OidcClient?> GetClientAsync(string clientId, CancellationToken ct)
        => executor.QuerySingleAsync<OidcClient>(SurrealQuery<OidcClient>.Key(clientId), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<OidcClient>> ListClientsAsync(CancellationToken ct)
        => await executor.QueryAsync<OidcClient>(SurrealQuery<OidcClient>.From().Where(c => c.DisplayName != ""), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<OidcClient>> ListActiveClientsAsync(CancellationToken ct)
        => await executor.QueryAsync<OidcClient>(SurrealQuery<OidcClient>.From().Where(c => c.Status == "active"), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<OidcClient>> ListClientsByTenantAsync(string tenantId, CancellationToken ct)
        => await executor.QueryAsync<OidcClient>(SurrealQuery<OidcClient>.From().Where(c => c.TenantId == tenantId), ct);

    /// <inheritdoc/>
    public async Task<bool> CreateClientAsync(OidcClient client, CancellationToken ct)
    {
        var created = await TryCreateAsync(client, ct);
        cache.Remove(OidcCorsPolicyProvider.OriginsCacheKey);
        return created;
    }

    /// <inheritdoc/>
    public async Task<bool> RetireClientAsync(string clientId, DateTimeOffset now, CancellationToken ct)
    {
        var query = SurrealWriter.UpdateOnly<OidcClient>(clientId)
            .Where(c => c.Status == "active")
            .Set(c => c.Status, "retired")
            .Set(c => c.RetiredAt, now).Build();
        var retired = await AffectedOneAsync<OidcClient>(query, ct);
        cache.Remove(OidcCorsPolicyProvider.OriginsCacheKey);
        return retired;
    }

    /// <inheritdoc/>
    public async Task<bool> IsRetiredAsync(string value, CancellationToken ct)
        => await executor.QuerySingleAsync<OidcRetiredHost>(SurrealQuery<OidcRetiredHost>.Key(OidcIds.Hash("retired", value)), ct) is not null;

    /// <inheritdoc/>
    public Task AddRetiredAsync(string value, DateTimeOffset now, CancellationToken ct)
        => TryCreateAsync(new OidcRetiredHost { Id = OidcIds.Hash("retired", value), RetiredAt = now }, ct);

    /// <inheritdoc/>
    public Task CreatePendingAsync(OidcPendingRequest request, CancellationToken ct) => CreateAsync(request, ct);

    /// <inheritdoc/>
    public Task<OidcPendingRequest?> GetPendingAsync(string id, CancellationToken ct)
        => executor.QuerySingleAsync<OidcPendingRequest>(SurrealQuery<OidcPendingRequest>.Key(id), ct);

    /// <inheritdoc/>
    public async Task<bool> TryDeletePendingAsync(string id, CancellationToken ct)
    {
        var query = SurrealWriter.DeleteOnly<OidcPendingRequest>(id).Where(r => r.ClientId != "").Build();
        return await AffectedOneAsync<OidcPendingRequest>(query, ct);
    }

    /// <inheritdoc/>
    public async Task<int> SweepExpiredPendingAsync(DateTimeOffset now, CancellationToken ct, int batchSize = 200, int maxBatches = 25)
    {
        var removed = 0;
        for (var batch = 0; batch < maxBatches; batch++)
        {
            var expired = await executor.QueryAsync<OidcPendingRequest>(
                SurrealQuery<OidcPendingRequest>.From().Where(r => r.ExpiresAt < now).Limit(batchSize), ct);
            foreach (var row in expired)
                if (await AffectedOneAsync<OidcPendingRequest>(SurrealWriter.DeleteOnly<OidcPendingRequest>(row.Id).Where(r => r.ExpiresAt < now).Build(), ct))
                    removed++;
            if (expired.Count < batchSize) break;
        }
        return removed;
    }

    /// <inheritdoc/>
    public async Task<bool> TryClaimSignupAsync(string id, CancellationToken ct)
        => await AffectedOneAsync<OidcPendingRequest>(SurrealWriter.UpdateOnly<OidcPendingRequest>(id)
            .Where(r => r.SignupClaimed == false).Set(r => r.SignupClaimed, true).Build(), ct);

    /// <inheritdoc/>
    public Task CreateCodeAsync(OidcAuthorizationCode code, CancellationToken ct) => CreateAsync(code, ct);

    /// <inheritdoc/>
    public Task<OidcAuthorizationCode?> GetCodeAsync(string codeId, CancellationToken ct)
        => executor.QuerySingleAsync<OidcAuthorizationCode>(SurrealQuery<OidcAuthorizationCode>.Key(codeId), ct);

    /// <inheritdoc/>
    public async Task<bool> TryConsumeCodeAsync(string codeId, DateTimeOffset now, CancellationToken ct)
    {
        var query = SurrealWriter.UpdateOnly<OidcAuthorizationCode>(codeId)
            .Where(c => c.ConsumedAt == null && c.ExpiresAt > now)
            .Set(c => c.ConsumedAt, now).Build();
        return await AffectedOneAsync<OidcAuthorizationCode>(query, ct);
    }

    /// <inheritdoc/>
    public async Task SetAccessJtiAsync(string codeId, string jti, CancellationToken ct)
    {
        var query = SurrealWriter.UpdateOnly<OidcAuthorizationCode>(codeId)
            .Where(c => c.ClientId != "")
            .Set(c => c.AccessJti, jti).Build();
        await AffectedOneAsync<OidcAuthorizationCode>(query, ct);
    }

    /// <inheritdoc/>
    public async Task RevokeCodeAsync(string codeId, DateTimeOffset now, CancellationToken ct)
    {
        var query = SurrealWriter.UpdateOnly<OidcAuthorizationCode>(codeId)
            .Where(c => c.RevokedAt == null)
            .Set(c => c.RevokedAt, now).Build();
        await AffectedOneAsync<OidcAuthorizationCode>(query, ct);
    }

    /// <inheritdoc/>
    public async Task<bool> IsAccessJtiRevokedAsync(string jti, CancellationToken ct)
    {
        var row = await executor.QuerySingleAsync<OidcAuthorizationCode>(
            SurrealQuery<OidcAuthorizationCode>.From().Where(c => c.AccessJti == jti).Limit(1), ct);
        // An unknown jti is refused too: only tokens this server issued from a code are valid.
        return row is null || row.RevokedAt is not null;
    }

    /// <inheritdoc/>
    public async Task RevokeAccessForUserClientAsync(string userId, string clientId, DateTimeOffset now, CancellationToken ct)
    {
        var codes = await executor.QueryAsync<OidcAuthorizationCode>(
            SurrealQuery<OidcAuthorizationCode>.From().Where(c => c.UserId == userId && c.ClientId == clientId && c.RevokedAt == null), ct);
        foreach (var code in codes) await RevokeCodeAsync(code.Id, now, ct);
    }

    /// <inheritdoc/>
    public async Task<OidcPairwiseSubject> GetOrCreatePairwiseAsync(OidcPairwiseSubject candidate, CancellationToken ct)
    {
        var existing = await executor.QuerySingleAsync<OidcPairwiseSubject>(SurrealQuery<OidcPairwiseSubject>.Key(candidate.Id), ct);
        if (existing is not null) return existing;
        await TryCreateAsync(candidate, ct);
        return await executor.QuerySingleAsync<OidcPairwiseSubject>(SurrealQuery<OidcPairwiseSubject>.Key(candidate.Id), ct) ?? candidate;
    }

    /// <inheritdoc/>
    public Task<OidcPairwiseSubject?> GetPairwiseBySubAsync(string clientId, string sub, CancellationToken ct)
        => executor.QuerySingleAsync<OidcPairwiseSubject>(
            SurrealQuery<OidcPairwiseSubject>.From().Where(p => p.ClientId == clientId && p.Sub == sub).Limit(1), ct);

    /// <inheritdoc/>
    public Task<OidcClientConsent?> GetConsentAsync(string userId, string clientId, CancellationToken ct)
        => executor.QuerySingleAsync<OidcClientConsent>(SurrealQuery<OidcClientConsent>.Key(OidcIds.Hash(userId, clientId)), ct);

    /// <inheritdoc/>
    public Task UpsertConsentAsync(OidcClientConsent consent, CancellationToken ct) => UpsertAsync(consent, ct);

    /// <inheritdoc/>
    public async Task RevokeConsentAsync(string userId, string clientId, DateTimeOffset now, CancellationToken ct)
    {
        var query = SurrealWriter.UpdateOnly<OidcClientConsent>(OidcIds.Hash(userId, clientId))
            .Where(c => c.RevokedAt == null)
            .Set(c => c.RevokedAt, now).Build();
        await AffectedOneAsync<OidcClientConsent>(query, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<OidcSigningKey>> ListKeysAsync(string purpose, CancellationToken ct)
        => await executor.QueryAsync<OidcSigningKey>(
            SurrealQuery<OidcSigningKey>.From().Where(k => k.Purpose == purpose && k.State != "retired").OrderByDescending(k => k.CreatedAt), ct);

    /// <inheritdoc/>
    public Task CreateKeyAsync(OidcSigningKey key, CancellationToken ct) => CreateAsync(key, ct);

    /// <inheritdoc/>
    public async Task<bool> TryTransitionKeyAsync(string kid, string from, string to, DateTimeOffset now, DateTimeOffset? retireAfter, CancellationToken ct)
    {
        var update = SurrealWriter.UpdateOnly<OidcSigningKey>(kid)
            .Where(k => k.State == from)
            .Set(k => k.State, to);
        if (to == "retiring") update = update.Set(k => k.RetiringAt, now);
        if (retireAfter is { } after) update = update.Set(k => k.RetireAfter, after);
        return await AffectedOneAsync<OidcSigningKey>(update.Build(), ct);
    }

    /// <inheritdoc/>
    public Task<OidcEmailProof?> GetEmailProofAsync(string userId, CancellationToken ct)
        => executor.QuerySingleAsync<OidcEmailProof>(SurrealQuery<OidcEmailProof>.Key(userId), ct);

    /// <inheritdoc/>
    public Task UpsertEmailProofAsync(OidcEmailProof proof, CancellationToken ct) => UpsertAsync(proof, ct);

    /// <inheritdoc/>
    public async Task<bool> TryClaimEmailProofAttemptAsync(string userId, long observed, CancellationToken ct)
    {
        var query = SurrealWriter.UpdateOnly<OidcEmailProof>(userId)
            .Where(p => p.PendingAttempts == observed)
            .Set(p => p.PendingAttempts, observed + 1).Build();
        return await AffectedOneAsync<OidcEmailProof>(query, ct);
    }

    /// <inheritdoc/>
    public Task<TenantProfile?> GetProfileAsync(string tenantId, CancellationToken ct)
        => executor.QuerySingleAsync<TenantProfile>(SurrealQuery<TenantProfile>.Key(tenantId), ct);

    /// <inheritdoc/>
    public Task<TenantMembership?> GetMembershipAsync(string tenantId, string userId, CancellationToken ct)
        => executor.QuerySingleAsync<TenantMembership>(SurrealQuery<TenantMembership>.Key(OidcIds.Hash(tenantId, userId)), ct);

    /// <inheritdoc/>
    public Task UpsertMembershipAsync(TenantMembership membership, CancellationToken ct) => UpsertAsync(membership, ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<TenantMembership>> ListMembershipsByUserAsync(string userId, CancellationToken ct)
        => await executor.QueryAsync<TenantMembership>(SurrealQuery<TenantMembership>.From().Where(m => m.UserId == userId), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<TenantMembership>> ListMembershipsByTenantAsync(string tenantId, CancellationToken ct)
        => await executor.QueryAsync<TenantMembership>(SurrealQuery<TenantMembership>.From().Where(m => m.TenantId == tenantId), ct);

    private async Task CreateAsync<T>(T row, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        var response = await executor.ExecuteAsync(SurrealWriter.Create(row), ct);
        response.EnsureAllOk();
    }

    /// <summary>Create that reports a unique/record-id collision as false instead of throwing.</summary>
    private async Task<bool> TryCreateAsync<T>(T row, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        try
        {
            await CreateAsync(row, ct);
            return true;
        }
        catch (SurrealStatementException ex) when (SurrealIdempotencyLedger.IsUniqueViolation(ex.Message))
        {
            return false;
        }
    }

    private async Task UpsertAsync<T>(T row, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        var response = await executor.ExecuteAsync(SurrealWriter.Upsert(row), ct);
        response.EnsureAllOk();
    }

    private async Task<bool> AffectedOneAsync<T>(SurrealQuery query, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        var response = await executor.ExecuteAsync(query, ct);
        response.EnsureAllOk();
        return response.GetValues<T>(0).Count == 1;
    }
}
