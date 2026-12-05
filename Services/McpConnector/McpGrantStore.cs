using AZOA.WebAPI.Models.Oidc;
using SurrealForge.Client;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>Typed persistence for connector grants, rotating refresh tokens and the write-tool audit (single-record CAS, no raw SurrealQL).</summary>
public interface IMcpGrantStore
{
    Task CreateGrantAsync(McpGrant grant, CancellationToken ct);
    Task<McpGrant?> GetGrantAsync(string grantId, CancellationToken ct);

    /// <summary>The grant created by exchanging the code with digest id <paramref name="codeId"/>, if any.</summary>
    Task<McpGrant?> GetGrantByCodeAsync(string codeId, CancellationToken ct);

    /// <summary>The member's grants that are neither revoked nor past their absolute end.</summary>
    Task<IReadOnlyList<McpGrant>> ListLiveGrantsAsync(string userId, DateTimeOffset now, CancellationToken ct);

    /// <summary>CAS <c>revoked_at = NONE</c> to now; true for the caller that revoked it.</summary>
    Task<bool> RevokeGrantAsync(string grantId, string reason, DateTimeOffset now, CancellationToken ct);

    Task TouchGrantAsync(string grantId, DateTimeOffset now, CancellationToken ct);

    Task CreateRefreshAsync(McpRefreshToken token, CancellationToken ct);
    Task<McpRefreshToken?> GetRefreshAsync(string tokenId, CancellationToken ct);

    /// <summary>Single-use CAS on <c>consumed_at = NONE AND expires_at &gt; now</c>; true for exactly one caller.</summary>
    Task<bool> TryConsumeRefreshAsync(string tokenId, DateTimeOffset now, CancellationToken ct);

    Task AppendAuditAsync(McpToolAudit audit, CancellationToken ct);

    Task<McpRunConfirmation?> GetConfirmationAsync(string confirmationId, CancellationToken ct);

    /// <summary>Creates the pending confirmation unless one exists; returns the stored row.</summary>
    Task<McpRunConfirmation> GetOrCreateConfirmationAsync(McpRunConfirmation candidate, CancellationToken ct);

    /// <summary>CAS pending to <paramref name="status"/>; true for the caller that decided it.</summary>
    Task<bool> DecideConfirmationAsync(string confirmationId, string status, DateTimeOffset now, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class SurrealMcpGrantStore(ISurrealExecutor executor) : IMcpGrantStore
{
    /// <inheritdoc/>
    public Task CreateGrantAsync(McpGrant grant, CancellationToken ct) => CreateAsync(grant, ct);

    /// <inheritdoc/>
    public Task<McpGrant?> GetGrantAsync(string grantId, CancellationToken ct)
        => executor.QuerySingleAsync<McpGrant>(SurrealQuery<McpGrant>.Key(grantId), ct);

    /// <inheritdoc/>
    public Task<McpGrant?> GetGrantByCodeAsync(string codeId, CancellationToken ct)
        => executor.QuerySingleAsync<McpGrant>(SurrealQuery<McpGrant>.From().Where(g => g.CodeId == codeId).Limit(1), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<McpGrant>> ListLiveGrantsAsync(string userId, DateTimeOffset now, CancellationToken ct)
        => await executor.QueryAsync<McpGrant>(SurrealQuery<McpGrant>.From()
            .Where(g => g.UserId == userId && g.RevokedAt == null && g.ExpiresAt > now).OrderByDescending(g => g.CreatedAt), ct);

    /// <inheritdoc/>
    public async Task<bool> RevokeGrantAsync(string grantId, string reason, DateTimeOffset now, CancellationToken ct)
        => await AffectedOneAsync<McpGrant>(SurrealWriter.UpdateOnly<McpGrant>(grantId)
            .Where(g => g.RevokedAt == null)
            .Set(g => g.RevokedAt, now)
            .Set(g => g.RevokedReason, reason).Build(), ct);

    /// <inheritdoc/>
    public async Task TouchGrantAsync(string grantId, DateTimeOffset now, CancellationToken ct)
        => await AffectedOneAsync<McpGrant>(SurrealWriter.UpdateOnly<McpGrant>(grantId)
            .Where(g => g.RevokedAt == null).Set(g => g.LastUsedAt, now).Build(), ct);

    /// <inheritdoc/>
    public Task CreateRefreshAsync(McpRefreshToken token, CancellationToken ct) => CreateAsync(token, ct);

    /// <inheritdoc/>
    public Task<McpRefreshToken?> GetRefreshAsync(string tokenId, CancellationToken ct)
        => executor.QuerySingleAsync<McpRefreshToken>(SurrealQuery<McpRefreshToken>.Key(tokenId), ct);

    /// <inheritdoc/>
    public async Task<bool> TryConsumeRefreshAsync(string tokenId, DateTimeOffset now, CancellationToken ct)
        => await AffectedOneAsync<McpRefreshToken>(SurrealWriter.UpdateOnly<McpRefreshToken>(tokenId)
            .Where(t => t.ConsumedAt == null && t.ExpiresAt > now)
            .Set(t => t.ConsumedAt, now).Build(), ct);

    /// <inheritdoc/>
    public Task AppendAuditAsync(McpToolAudit audit, CancellationToken ct) => CreateAsync(audit, ct);

    /// <inheritdoc/>
    public Task<McpRunConfirmation?> GetConfirmationAsync(string confirmationId, CancellationToken ct)
        => executor.QuerySingleAsync<McpRunConfirmation>(SurrealQuery<McpRunConfirmation>.Key(confirmationId), ct);

    /// <inheritdoc/>
    public async Task<McpRunConfirmation> GetOrCreateConfirmationAsync(McpRunConfirmation candidate, CancellationToken ct)
    {
        if (await GetConfirmationAsync(candidate.Id, ct) is { } existing) return existing;
        try { await CreateAsync(candidate, ct); }
        catch (SurrealStatementException ex) when (SurrealForge.Client.Idempotency.SurrealIdempotencyLedger.IsUniqueViolation(ex.Message)) { }
        return await GetConfirmationAsync(candidate.Id, ct) ?? candidate;
    }

    /// <inheritdoc/>
    public async Task<bool> DecideConfirmationAsync(string confirmationId, string status, DateTimeOffset now, CancellationToken ct)
        => await AffectedOneAsync<McpRunConfirmation>(SurrealWriter.UpdateOnly<McpRunConfirmation>(confirmationId)
            .Where(c => c.Status == "pending").Set(c => c.Status, status).Set(c => c.DecidedAt, now).Build(), ct);

    private async Task CreateAsync<T>(T row, CancellationToken ct) where T : class, ISurrealRecord, new()
        => (await executor.ExecuteAsync(SurrealWriter.Create(row), ct)).EnsureAllOk();

    private async Task<bool> AffectedOneAsync<T>(SurrealQuery query, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        var response = await executor.ExecuteAsync(query, ct);
        response.EnsureAllOk();
        return response.GetValues<T>(0).Count == 1;
    }
}
