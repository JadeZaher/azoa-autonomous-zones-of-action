// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.Notifications;

public interface IMemberNotificationFanoutService
{
    Task<NotificationFanoutResult> SendPushAlertAsync(
        Guid userId,
        NotificationAlertCategory category,
        WebPushNotificationPayload payload,
        CancellationToken ct = default);
}

public sealed class MemberNotificationFanoutService(
    INotificationChannelStore store,
    IWebPushDeliveryService pushDelivery,
    TimeProvider clock,
    ILogger<MemberNotificationFanoutService> logger) : IMemberNotificationFanoutService
{
    public async Task<NotificationFanoutResult> SendPushAlertAsync(
        Guid userId,
        NotificationAlertCategory category,
        WebPushNotificationPayload payload,
        CancellationToken ct = default)
    {
        if (!pushDelivery.IsConfigured)
            return new NotificationFanoutResult(0, 0, 0, SkippedDisabledOrQuiet: true);

        try
        {
            var prefs = await store.GetPreferencesAsync(userId, ct);
            if (category != NotificationAlertCategory.Test)
            {
                if (!prefs.WebPushEnabled)
                    return new NotificationFanoutResult(0, 0, 0, SkippedDisabledOrQuiet: true);

                if ((category == NotificationAlertCategory.Workflow || category == NotificationAlertCategory.Money) &&
                    ((category == NotificationAlertCategory.Workflow && !prefs.WorkflowUpdatesPush) ||
                     QuietHoursEvaluator.IsWithinQuietHours(prefs.QuietHoursStartUtc, prefs.QuietHoursEndUtc, clock.GetUtcNow())))
                {
                    return new NotificationFanoutResult(0, 0, 0, SkippedDisabledOrQuiet: true);
                }
            }

            var subscriptions = await store.ListPushSubscriptionsAsync(userId, ct);
            if (subscriptions.Count == 0)
                return new NotificationFanoutResult(0, 0, 0);

            var attempted = 0;
            var sent = 0;
            var pruned = 0;
            var now = clock.GetUtcNow();

            foreach (var sub in subscriptions)
            {
                attempted++;
                var target = new PushSubscriptionTarget(sub.Id, sub.UserId, sub.Endpoint, sub.P256dh, sub.Auth);
                var result = await pushDelivery.SendAsync(target, payload, ct);
                if (result.Succeeded)
                {
                    sent++;
                    await store.MarkPushSuccessAsync(sub.UserId, sub.Id, now, ct);
                }
                else if (result.PermanentGone)
                {
                    pruned++;
                    await store.DeleteExpiredSubscriptionAsync(sub.UserId, sub.Id, ct);
                }
                else
                {
                    await store.MarkPushFailureAsync(sub.UserId, sub.Id, now, ct);
                }
            }

            return new NotificationFanoutResult(attempted, sent, pruned);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Best-effort push fanout failed for user {UserId}", userId);
            return new NotificationFanoutResult(0, 0, 0);
        }
    }
}
