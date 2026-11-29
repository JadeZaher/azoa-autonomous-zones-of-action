// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.StepUp;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.StepUp;

/// <inheritdoc/>
public sealed class SurrealStepUpDeviceStore(ISurrealExecutor executor) : IStepUpDeviceStore
{
    /// <inheritdoc/>
    public async Task CreateAsync(StepUpDevice device, CancellationToken ct)
        => (await executor.ExecuteAsync(SurrealWriter.Create(device), ct)).EnsureAllOk();

    /// <inheritdoc/>
    public Task<StepUpDevice?> GetAsync(string deviceId, CancellationToken ct)
        => executor.QuerySingleAsync<StepUpDevice>(SurrealQuery<StepUpDevice>.Key(deviceId), ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<StepUpDevice>> ListForUserAsync(string userId, CancellationToken ct)
    {
        var rows = await executor.QueryAsync<StepUpDevice>(
            SurrealQuery<StepUpDevice>.From().Where(row => row.UserId == userId && row.State != "removed").OrderBy(row => row.EnrolledAt), ct);
        return rows.ToList();
    }

    /// <inheritdoc/>
    public async Task<bool> TryChangeStateAsync(StepUpDevice device, string newState, DateTimeOffset? removalEffectiveAt, CancellationToken ct)
    {
        var expectedVersion = device.StateVersion;
        var update = SurrealWriter.UpdateOnly<StepUpDevice>(device.Id)
            .Where(row => row.StateVersion == expectedVersion)
            .Set(row => row.State, newState)
            .Set(row => row.StateVersion, expectedVersion + 1);
        update = removalEffectiveAt is { } effective
            ? update.Set(row => row.RemovalEffectiveAt, effective)
            : update.Unset(row => row.RemovalEffectiveAt);
        var response = await executor.ExecuteAsync(update.Build(), ct);
        response.EnsureAllOk();
        return response.GetValues<StepUpDevice>(0).SingleOrDefault() is not null;
    }
}

/// <inheritdoc/>
public sealed class SurrealStepUpEnrolmentTokenStore(ISurrealExecutor executor) : IStepUpEnrolmentTokenStore
{
    /// <inheritdoc/>
    public async Task CreateAsync(StepUpEnrolmentToken token, CancellationToken ct)
        => (await executor.ExecuteAsync(SurrealWriter.Create(token), ct)).EnsureAllOk();

    /// <inheritdoc/>
    public Task<StepUpEnrolmentToken?> GetAsync(string digestHex, CancellationToken ct)
        => executor.QuerySingleAsync<StepUpEnrolmentToken>(SurrealQuery<StepUpEnrolmentToken>.Key(digestHex), ct);

    /// <inheritdoc/>
    public async Task<bool> TryConsumeAsync(string digestHex, DateTimeOffset now, CancellationToken ct)
    {
        var update = SurrealWriter.UpdateOnly<StepUpEnrolmentToken>(digestHex)
            .Where(row => row.ConsumedAt == null && row.ExpiresAt > now)
            .Set(row => row.ConsumedAt, now);
        var response = await executor.ExecuteAsync(update.Build(), ct);
        response.EnsureAllOk();
        return response.GetValues<StepUpEnrolmentToken>(0).SingleOrDefault() is not null;
    }
}

/// <inheritdoc/>
public sealed class SurrealStepUpApprovalStore(ISurrealExecutor executor) : IStepUpApprovalStore
{
    /// <inheritdoc/>
    public async Task<bool> TryCreateAsync(StepUpApproval approval, CancellationToken ct)
    {
        try
        {
            (await executor.ExecuteAsync(SurrealWriter.Create(approval), ct)).EnsureAllOk();
            return true;
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message))
        {
            return false;
        }
    }

    /// <inheritdoc/>
    public Task<StepUpApproval?> GetAsync(string requestId, CancellationToken ct)
        => executor.QuerySingleAsync<StepUpApproval>(SurrealQuery<StepUpApproval>.Key(requestId), ct);

    /// <inheritdoc/>
    public async Task<StepUpApproval?> FindByIdempotencyAsync(string scope, string digest, CancellationToken ct)
    {
        var rows = await executor.QueryAsync<StepUpApproval>(
            SurrealQuery<StepUpApproval>.From().Where(row => row.IdempotencyScope == scope && row.IdempotencyDigest == digest).Limit(1), ct);
        return rows.FirstOrDefault();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<StepUpApproval>> ListPendingForDeviceAsync(string deviceId, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await executor.QueryAsync<StepUpApproval>(
            SurrealQuery<StepUpApproval>.From()
                .Where(row => row.DeviceId == deviceId && row.Status == "pending" && row.ExpiresAt > now)
                .OrderBy(row => row.IssuedAt).Limit(50), ct);
        return rows.ToList();
    }

    /// <inheritdoc/>
    public async Task<StepUpApproval?> TryTransitionAsync(StepUpApproval current, string newStatus, string? signaturesJson,
        DateTimeOffset now, CancellationToken ct)
    {
        var expectedVersion = current.StateVersion;
        var expectedStatus = current.Status;
        var update = SurrealWriter.UpdateOnly<StepUpApproval>(current.Id)
            .Where(row => row.StateVersion == expectedVersion && row.Status == expectedStatus)
            .Set(row => row.Status, newStatus)
            .Set(row => row.StateVersion, expectedVersion + 1);
        if (signaturesJson is not null) update = update.Set(row => row.SignaturesJson, signaturesJson);
        if (newStatus is "approved" or "rejected" or "expired") update = update.Set(row => row.DecidedAt, now);
        if (newStatus == "consumed") update = update.Set(row => row.ConsumedAt, now);
        var response = await executor.ExecuteAsync(update.Build(), ct);
        response.EnsureAllOk();
        return response.GetValues<StepUpApproval>(0).SingleOrDefault();
    }
}

/// <inheritdoc/>
public sealed class SurrealStepUpWebhookStore(ISurrealExecutor executor) : IStepUpWebhookStore
{
    /// <inheritdoc/>
    public async Task EnqueueAsync(StepUpWebhookDelivery delivery, CancellationToken ct)
    {
        try
        {
            (await executor.ExecuteAsync(SurrealWriter.Create(delivery), ct)).EnsureAllOk();
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message))
        {
            // One delivery per approval: a second terminal transition attempt is a no-op.
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<StepUpWebhookDelivery>> ClaimDueAsync(DateTimeOffset now, TimeSpan lease, int batch, CancellationToken ct)
    {
        var due = await executor.QueryAsync<StepUpWebhookDelivery>(
            SurrealQuery<StepUpWebhookDelivery>.From()
                .Where(row => row.State == "pending" && row.NextAttemptAt <= now && (row.LeaseExpiresAt == null || row.LeaseExpiresAt <= now))
                .OrderBy(row => row.NextAttemptAt).Limit(batch), ct);
        var claimed = new List<StepUpWebhookDelivery>();
        foreach (var candidate in due)
        {
            var expectedVersion = candidate.StateVersion;
            var token = Guid.NewGuid().ToString("N");
            var update = SurrealWriter.UpdateOnly<StepUpWebhookDelivery>(candidate.Id)
                .Where(row => row.StateVersion == expectedVersion && row.State == "pending")
                .Set(row => row.LeaseToken, token)
                .Set(row => row.LeaseExpiresAt, now + lease)
                .Set(row => row.Attempts, candidate.Attempts + 1)
                .Set(row => row.StateVersion, expectedVersion + 1);
            var response = await executor.ExecuteAsync(update.Build(), ct);
            response.EnsureAllOk();
            if (response.GetValues<StepUpWebhookDelivery>(0).SingleOrDefault() is { } saved) claimed.Add(saved);
        }
        return claimed;
    }

    /// <inheritdoc/>
    public async Task<bool> CompleteAsync(StepUpWebhookDelivery leased, string state, DateTimeOffset nextAttemptAt, CancellationToken ct)
    {
        var expectedVersion = leased.StateVersion;
        var update = SurrealWriter.UpdateOnly<StepUpWebhookDelivery>(leased.Id)
            .Where(row => row.StateVersion == expectedVersion)
            .Set(row => row.State, state)
            .Set(row => row.NextAttemptAt, nextAttemptAt)
            .Set(row => row.StateVersion, expectedVersion + 1)
            .Unset(row => row.LeaseToken)
            .Unset(row => row.LeaseExpiresAt);
        var response = await executor.ExecuteAsync(update.Build(), ct);
        response.EnsureAllOk();
        return response.GetValues<StepUpWebhookDelivery>(0).SingleOrDefault() is not null;
    }
}
