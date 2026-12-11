// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Notifications;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

public sealed class SurrealNotificationChannelStore(ISurrealExecutor executor, TimeProvider clock) : INotificationChannelStore
{
    public const int MaxPushSubscriptionsPerUser = 20;

    public async Task<UserNotificationPreference> GetPreferencesAsync(Guid userId, CancellationToken ct = default)
    {
        var userKey = userId.ToString("N");
        var existing = await executor.QuerySingleAsync<UserNotificationPreference>(
            SurrealQuery<UserNotificationPreference>.Key(userKey), ct);
        if (existing is not null)
            return existing;

        return new UserNotificationPreference
        {
            Id = userKey,
            UserId = userKey,
            EmailEnabled = true,
            WebPushEnabled = true,
            SecurityAlertsEmail = true,
            WorkflowUpdatesPush = true,
            QuietHoursStartUtc = null,
            QuietHoursEndUtc = null,
            UpdatedAt = clock.GetUtcNow(),
        };
    }

    public async Task<UserNotificationPreference> UpsertPreferencesAsync(UserNotificationPreference preferences, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        preferences.Id = preferences.UserId;
        preferences.UpdatedAt = now;

        var existing = await executor.QuerySingleAsync<UserNotificationPreference>(
            SurrealQuery<UserNotificationPreference>.Key(preferences.Id), ct);

        if (existing is null)
        {
            (await executor.ExecuteAsync(SurrealWriter.Create(preferences), ct)).EnsureAllOk();
            return preferences;
        }

        var update = SurrealWriter.UpdateOnly<UserNotificationPreference>(preferences.Id)
            .Where(row => row.UserId == preferences.UserId)
            .Set(row => row.EmailEnabled, preferences.EmailEnabled)
            .Set(row => row.WebPushEnabled, preferences.WebPushEnabled)
            .Set(row => row.SecurityAlertsEmail, preferences.SecurityAlertsEmail)
            .Set(row => row.WorkflowUpdatesPush, preferences.WorkflowUpdatesPush)
            .Set(row => row.UpdatedAt, now);

        update = preferences.QuietHoursStartUtc is { } start
            ? update.Set(row => row.QuietHoursStartUtc, start)
            : update.Unset(row => row.QuietHoursStartUtc);

        update = preferences.QuietHoursEndUtc is { } end
            ? update.Set(row => row.QuietHoursEndUtc, end)
            : update.Unset(row => row.QuietHoursEndUtc);

        (await executor.ExecuteAsync(update.Build(), ct)).EnsureAllOk();
        return preferences;
    }

    public async Task<IReadOnlyList<PushSubscriptionRecord>> ListPushSubscriptionsAsync(Guid userId, CancellationToken ct = default)
    {
        var userKey = userId.ToString("N");
        var rows = await executor.QueryAsync<PushSubscriptionRecord>(
            SurrealQuery<PushSubscriptionRecord>.From()
                .Where(row => row.UserId == userKey)
                .OrderByDescending(row => row.UpdatedAt), ct);
        return rows.ToList();
    }

    public async Task<PushSubscriptionRecord> UpsertPushSubscriptionAsync(
        Guid userId,
        string endpoint,
        string p256dh,
        string auth,
        string? userAgent,
        CancellationToken ct = default)
    {
        var userKey = userId.ToString("N");
        var subId = ComputeSubscriptionId(userKey, endpoint);
        var now = clock.GetUtcNow();
        var cleanAgent = string.IsNullOrWhiteSpace(userAgent) ? null : userAgent.Trim()[..Math.Min(userAgent.Trim().Length, 256)];

        var existing = await executor.QuerySingleAsync<PushSubscriptionRecord>(
            SurrealQuery<PushSubscriptionRecord>.Key(subId), ct);

        if (existing is not null && existing.UserId == userKey)
        {
            var update = SurrealWriter.UpdateOnly<PushSubscriptionRecord>(subId)
                .Where(row => row.UserId == userKey)
                .Set(row => row.Endpoint, endpoint)
                .Set(row => row.P256dh, p256dh)
                .Set(row => row.Auth, auth)
                .Set(row => row.UpdatedAt, now)
                .Set(row => row.FailureCount, 0);

            update = cleanAgent is not null
                ? update.Set(row => row.UserAgent, cleanAgent)
                : update.Unset(row => row.UserAgent);

            (await executor.ExecuteAsync(update.Build(), ct)).EnsureAllOk();
            existing.Endpoint = endpoint;
            existing.P256dh = p256dh;
            existing.Auth = auth;
            existing.UserAgent = cleanAgent;
            existing.UpdatedAt = now;
            existing.FailureCount = 0;
            return existing;
        }

        // Bound active push subscriptions per user by pruning oldest beyond limit.
        var current = await ListPushSubscriptionsAsync(userId, ct);
        if (current.Count >= MaxPushSubscriptionsPerUser)
        {
            foreach (var stale in current.Skip(MaxPushSubscriptionsPerUser - 1))
            {
                await DeletePushSubscriptionAsync(userId, stale.Id, ct);
            }
        }

        var record = new PushSubscriptionRecord
        {
            Id = subId,
            UserId = userKey,
            Endpoint = endpoint,
            P256dh = p256dh,
            Auth = auth,
            UserAgent = cleanAgent,
            CreatedAt = now,
            UpdatedAt = now,
            FailureCount = 0,
        };
        (await executor.ExecuteAsync(SurrealWriter.Create(record), ct)).EnsureAllOk();
        return record;
    }

    public async Task<bool> DeletePushSubscriptionAsync(Guid userId, string subscriptionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subscriptionId)) return false;
        var userKey = userId.ToString("N");
        var response = await executor.ExecuteAsync(
            SurrealWriter.DeleteOnly<PushSubscriptionRecord>(subscriptionId.Trim())
                .Where(row => row.UserId == userKey)
                .Build(), ct);
        response.EnsureAllOk();
        return response.GetValues<PushSubscriptionRecord>(0).Count == 1;
    }

    public async Task DeleteExpiredSubscriptionAsync(string userId, string subscriptionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subscriptionId) || string.IsNullOrWhiteSpace(userId)) return;
        var response = await executor.ExecuteAsync(
            SurrealWriter.DeleteOnly<PushSubscriptionRecord>(subscriptionId.Trim())
                .Where(row => row.UserId == userId)
                .Build(), ct);
        response.EnsureAllOk();
    }

    public async Task MarkPushSuccessAsync(string userId, string subscriptionId, DateTimeOffset at, CancellationToken ct = default)
    {
        var response = await executor.ExecuteAsync(
            SurrealWriter.UpdateOnly<PushSubscriptionRecord>(subscriptionId)
                .Where(row => row.UserId == userId)
                .Set(row => row.LastSuccessAt, at)
                .Set(row => row.FailureCount, 0)
                .Build(), ct);
        response.EnsureAllOk();
    }

    public async Task MarkPushFailureAsync(string userId, string subscriptionId, DateTimeOffset at, CancellationToken ct = default)
    {
        var existing = await executor.QuerySingleAsync<PushSubscriptionRecord>(
            SurrealQuery<PushSubscriptionRecord>.Key(subscriptionId), ct);
        if (existing is null || existing.UserId != userId) return;

        var response = await executor.ExecuteAsync(
            SurrealWriter.UpdateOnly<PushSubscriptionRecord>(subscriptionId)
                .Where(row => row.UserId == userId)
                .Set(row => row.LastFailureAt, at)
                .Set(row => row.FailureCount, existing.FailureCount + 1)
                .Build(), ct);
        response.EnsureAllOk();
    }

    public static string ComputeSubscriptionId(string userId, string endpoint)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{userId}|{endpoint}"));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }
}
