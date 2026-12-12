// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Services.Auth;

namespace AZOA.WebAPI.Services.Notifications;

/// <summary>One member-facing money notification. <see cref="EventKey"/> is the dedupe identity (one send per key, ever).</summary>
public sealed record MoneyNotification(Guid UserId, string EventKey, string Kind, string Title, string Body, string Url);

/// <summary>Tells a member about a money event; never throws. See <c>Services/Notifications/AGENTS.md</c> §money-events.</summary>
public interface IMoneyEventNotifier
{
    Task NotifyAsync(MoneyNotification notification, CancellationToken ct = default);
}

/// <summary>The email edge of the notifier, split out so the settlement flows can be tested without a mail provider.</summary>
public interface IMoneyMailChannel
{
    bool SendsMail { get; }

    /// <summary>True when the provider accepted the message; false for no address or a failed dispatch.</summary>
    Task<bool> TrySendAsync(Guid userId, string kind, string subject, string text, CancellationToken ct);
}

/// <summary>Resolves the member's address and sends through <see cref="OutboundMailService"/> (audited in the outbox).</summary>
public sealed class OutboundMailMoneyChannel(OutboundMailService mail, IUserStore users) : IMoneyMailChannel
{
    public bool SendsMail => mail.SendsMail;

    public async Task<bool> TrySendAsync(Guid userId, string kind, string subject, string text, CancellationToken ct)
    {
        if ((await users.GetByIdAsync(userId, ct)).Result is not { Email: { Length: > 0 } email }) return false;
        var message = new OutboundEmail(Guid.NewGuid(), kind, email, subject, text, System.Net.WebUtility.HtmlEncode(text));
        var sent = await mail.SendAsync(message, new MemberHandoffDelivery(email, subject, text), ct);
        return sent.Status == EmailDispatchStatus.Sent;
    }
}

/// <summary>
/// At-most-once Web Push + email per event key, honouring the member's channel preferences. Failures are logged and
/// swallowed: the money has already moved and a notification must never undo or fail it.
/// </summary>
public sealed class MoneyEventNotifier(
    IIdempotencyStore dedupe,
    IMemberNotificationFanoutService push,
    INotificationChannelStore preferences,
    IMoneyMailChannel mail,
    ILogger<MoneyEventNotifier> logger) : IMoneyEventNotifier
{
    public const string OperationType = "money-notification";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    public async Task NotifyAsync(MoneyNotification notification, CancellationToken ct = default)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(Budget);
        try
        {
            var key = $"money-notify:{notification.EventKey}";
            // Claim first: a replayed webhook or a rerun reconcile loses the claim and sends nothing.
            if (!(await dedupe.TryClaimAsync(key, OperationType, bounded.Token)).Won) return;

            await Guarded(notification, "push", () => push.SendPushAlertAsync(
                notification.UserId, NotificationAlertCategory.Money,
                new WebPushNotificationPayload(notification.Title, notification.Body, notification.Url), bounded.Token));

            await Guarded(notification, "email", async () =>
            {
                if (!mail.SendsMail) return;
                var prefs = await preferences.GetPreferencesAsync(notification.UserId, bounded.Token);
                if (prefs.EmailEnabled)
                    await mail.TrySendAsync(notification.UserId, notification.Kind, notification.Title, notification.Body, bounded.Token);
            });

            await dedupe.CompleteAsync(key, "sent", bounded.Token);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Money notification {EventKey} was not delivered.", notification.EventKey);
        }
    }

    private async Task Guarded(MoneyNotification notification, string channel, Func<Task> send)
    {
        try { await send(); }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Money notification {EventKey} failed on {Channel}.", notification.EventKey, channel);
        }
    }
}
