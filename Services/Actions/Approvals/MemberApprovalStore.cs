using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>Typed persistence for member approvals, step pre-authorisations and workflow run grants (single-record CAS, no raw SurrealQL).</summary>
public interface IMemberApprovalStore
{
    /// <summary>Creates the request row; false when it already exists (the existing row stands).</summary>
    Task<bool> TryCreateApprovalAsync(MemberApproval row, CancellationToken ct);

    Task<MemberApproval?> GetApprovalAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<MemberApproval>> ListPendingApprovalsAsync(string userId, CancellationToken ct);

    /// <summary>CAS pending to <paramref name="status"/>; true for the one caller that decided it.</summary>
    Task<bool> TryDecideApprovalAsync(string id, string status, string decidedBy, string? digest, DateTimeOffset now, CancellationToken ct);

    /// <summary>A re-parked step (its approval no longer matches a fresh render) asks again: approved/preauthorised back to pending.</summary>
    Task<bool> ReopenApprovalAsync(string id, DateTimeOffset expiresAt, CancellationToken ct);

    /// <summary>Records which device approval the member asked for (pending rows only).</summary>
    Task<bool> SetDeviceApprovalAsync(string id, string deviceApprovalId, CancellationToken ct);

    Task UpsertPreauthorisationAsync(MemberStepPreauthorisation row, CancellationToken ct);

    Task<MemberStepPreauthorisation?> GetPreauthorisationAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<MemberStepPreauthorisation>> ListPreauthorisationsAsync(string grantId, CancellationToken ct);

    Task<bool> RevokePreauthorisationAsync(string id, DateTimeOffset now, CancellationToken ct);

    Task<IReadOnlyList<WorkflowAccessGrant>> ListGrantsAsync(string actionId, CancellationToken ct);

    Task UpsertGrantAsync(WorkflowAccessGrant row, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class SurrealMemberApprovalStore(ISurrealExecutor executor) : IMemberApprovalStore
{
    /// <inheritdoc/>
    public async Task<bool> TryCreateApprovalAsync(MemberApproval row, CancellationToken ct)
    {
        try
        {
            (await executor.ExecuteAsync(SurrealWriter.Create(row), ct)).EnsureAllOk();
            return true;
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public Task<MemberApproval?> GetApprovalAsync(string id, CancellationToken ct)
        => executor.QuerySingleAsync<MemberApproval>(SurrealQuery<MemberApproval>.Key(id), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MemberApproval>> ListPendingApprovalsAsync(string userId, CancellationToken ct)
        => await executor.QueryAsync<MemberApproval>(SurrealQuery<MemberApproval>.From()
            .Where(a => a.UserId == userId && a.Status == "pending").OrderByDescending(a => a.CreatedAt), ct);

    /// <inheritdoc/>
    public Task<bool> TryDecideApprovalAsync(string id, string status, string decidedBy, string? digest, DateTimeOffset now, CancellationToken ct)
        => AffectedOneAsync<MemberApproval>(SurrealWriter.UpdateOnly<MemberApproval>(id)
            .Where(a => a.Status == "pending")
            .Set(a => a.Status, status).Set(a => a.DecidedBy, decidedBy).Set(a => a.Digest, digest ?? string.Empty).Set(a => a.DecidedAt, now).Build(), ct);

    /// <inheritdoc/>
    public Task<bool> ReopenApprovalAsync(string id, DateTimeOffset expiresAt, CancellationToken ct)
        => AffectedOneAsync<MemberApproval>(SurrealWriter.UpdateOnly<MemberApproval>(id)
            .Where(a => a.Status == "approved" || a.Status == "preauthorised")
            .Set(a => a.Status, "pending").Set(a => a.ExpiresAt, expiresAt).Build(), ct);

    /// <inheritdoc/>
    public Task<bool> SetDeviceApprovalAsync(string id, string deviceApprovalId, CancellationToken ct)
        => AffectedOneAsync<MemberApproval>(SurrealWriter.UpdateOnly<MemberApproval>(id)
            .Where(a => a.Status == "pending").Set(a => a.DeviceApprovalId, deviceApprovalId).Build(), ct);

    /// <inheritdoc/>
    public Task UpsertPreauthorisationAsync(MemberStepPreauthorisation row, CancellationToken ct) => ReplaceAsync(row, row.Id, SurrealWriter.DeleteOnly<MemberStepPreauthorisation>(row.Id).Where(p => p.UserId == row.UserId).Build(), ct);

    /// <inheritdoc/>
    public Task<MemberStepPreauthorisation?> GetPreauthorisationAsync(string id, CancellationToken ct)
        => executor.QuerySingleAsync<MemberStepPreauthorisation>(SurrealQuery<MemberStepPreauthorisation>.Key(id), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MemberStepPreauthorisation>> ListPreauthorisationsAsync(string grantId, CancellationToken ct)
        => await executor.QueryAsync<MemberStepPreauthorisation>(SurrealQuery<MemberStepPreauthorisation>.From().Where(p => p.GrantId == grantId), ct);

    /// <inheritdoc/>
    public Task<bool> RevokePreauthorisationAsync(string id, DateTimeOffset now, CancellationToken ct)
        => AffectedOneAsync<MemberStepPreauthorisation>(SurrealWriter.UpdateOnly<MemberStepPreauthorisation>(id)
            .Where(p => p.RevokedAt == null).Set(p => p.RevokedAt, now).Build(), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WorkflowAccessGrant>> ListGrantsAsync(string actionId, CancellationToken ct)
        => await executor.QueryAsync<WorkflowAccessGrant>(SurrealQuery<WorkflowAccessGrant>.From().Where(g => g.ActionId == actionId), ct);

    /// <inheritdoc/>
    public Task UpsertGrantAsync(WorkflowAccessGrant row, CancellationToken ct)
        => ReplaceAsync(row, row.Id, SurrealWriter.DeleteOnly<WorkflowAccessGrant>(row.Id).Where(g => g.ActionId == row.ActionId).Build(), ct);

    // Whole-row replace: an UPSERT never clears a field to NONE (e.g. revoked_at when a grant is re-opened), so delete then upsert (which omits NONE fields).
    private async Task ReplaceAsync<T>(T row, string id, SurrealQuery delete, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        if (await executor.QuerySingleAsync<T>(SurrealQuery<T>.Key(id), ct) is not null)
            (await executor.ExecuteAsync(delete, ct)).EnsureAllOk();
        (await executor.ExecuteAsync(SurrealWriter.Upsert(row), ct)).EnsureAllOk();
    }

    private async Task<bool> AffectedOneAsync<T>(SurrealQuery query, CancellationToken ct) where T : class, ISurrealRecord, new()
    {
        var response = await executor.ExecuteAsync(query, ct);
        response.EnsureAllOk();
        return response.GetValues<T>(0).Count == 1;
    }
}
