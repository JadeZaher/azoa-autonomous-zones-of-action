// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.Notifications;

public enum NotificationAlertCategory
{
    Security,
    Workflow,
    /// <summary>Funds applied, payout paid/failed, refund or dispute clawback. Needs web push on; honours quiet hours.</summary>
    Money,
    Test,
}

public sealed record WebPushNotificationPayload(
    string Title,
    string Body,
    string Url = "/overview");

public sealed record PushSubscriptionTarget(
    string SubscriptionId,
    string UserId,
    string Endpoint,
    string P256dh,
    string Auth);

public sealed record WebPushSendResult(
    bool Succeeded,
    bool PermanentGone = false,
    int? HttpStatus = null,
    string? ErrorCode = null);

public sealed record NotificationFanoutResult(
    int Attempted,
    int Sent,
    int Pruned,
    bool SkippedDisabledOrQuiet = false);

public static class QuietHoursEvaluator
{
    public static bool IsWithinQuietHours(int? startUtc, int? endUtc, DateTimeOffset nowUtc)
    {
        if (startUtc is null || endUtc is null) return false;
        var start = startUtc.Value;
        var end = endUtc.Value;
        if (start < 0 || start > 23 || end < 0 || end > 23 || start == end) return false;
        var hour = nowUtc.ToUniversalTime().Hour;
        return start < end
            ? hour >= start && hour < end
            : hour >= start || hour < end;
    }
}
