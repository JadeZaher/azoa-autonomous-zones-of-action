// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Services.Notifications;

public interface INotificationChannelStore
{
    Task<UserNotificationPreference> GetPreferencesAsync(Guid userId, CancellationToken ct = default);
    Task<UserNotificationPreference> UpsertPreferencesAsync(UserNotificationPreference preferences, CancellationToken ct = default);
    Task<IReadOnlyList<PushSubscriptionRecord>> ListPushSubscriptionsAsync(Guid userId, CancellationToken ct = default);
    Task<PushSubscriptionRecord> UpsertPushSubscriptionAsync(
        Guid userId,
        string endpoint,
        string p256dh,
        string auth,
        string? userAgent,
        CancellationToken ct = default);
    Task<bool> DeletePushSubscriptionAsync(Guid userId, string subscriptionId, CancellationToken ct = default);
    Task DeleteExpiredSubscriptionAsync(string userId, string subscriptionId, CancellationToken ct = default);
    Task MarkPushSuccessAsync(string userId, string subscriptionId, DateTimeOffset at, CancellationToken ct = default);
    Task MarkPushFailureAsync(string userId, string subscriptionId, DateTimeOffset at, CancellationToken ct = default);
}
