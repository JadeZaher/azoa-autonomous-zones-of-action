// SPDX-License-Identifier: UNLICENSED

using System.Threading.Channels;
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

/// <summary>Bounded hand-off between the money path and the sender; a full queue drops (never blocks).</summary>
public interface IMoneyNotificationQueue
{
    bool TryEnqueue(MoneyNotification notification);
    ChannelReader<MoneyNotification> Reader { get; }
}

public sealed class MoneyNotificationQueue(int capacity = MoneyNotificationQueue.DefaultCapacity) : IMoneyNotificationQueue
{
    public const int DefaultCapacity = 256;
    private readonly Channel<MoneyNotification> _channel = Channel.CreateBounded<MoneyNotification>(
        new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    public bool TryEnqueue(MoneyNotification notification) => _channel.Writer.TryWrite(notification);
    public ChannelReader<MoneyNotification> Reader => _channel.Reader;
}

/// <summary>
/// Request-path half: claims the dedupe key (one fast write) and enqueues. Never sends, never throws, never blocks.
/// A won claim whose message is then lost (full queue, crash) is logged at Error: at-most-once by design.
/// </summary>
public sealed class MoneyEventNotifier(
    IIdempotencyStore dedupe,
    IMoneyNotificationQueue queue,
    ILogger<MoneyEventNotifier> logger) : IMoneyEventNotifier
{
    public const string OperationType = "money-notification";
    public static string ClaimKey(string eventKey) => $"money-notify:{eventKey}";

    public async Task NotifyAsync(MoneyNotification notification, CancellationToken ct = default)
    {
        try
        {
            if (!(await dedupe.TryClaimAsync(ClaimKey(notification.EventKey), OperationType, ct)).Won) return;
            if (!queue.TryEnqueue(notification))
                logger.LogError("Money notification {EventKey} was LOST: the send queue is full.", notification.EventKey);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Money notification {EventKey} was not queued.", notification.EventKey);
        }
    }
}

/// <summary>
/// Sender half (scoped per message): Web Push per member preferences, then email. Each channel is guarded alone; a
/// push skipped for quiet hours or preference is dropped, not deferred, and does not stop the email.
/// </summary>
public sealed class MoneyNotificationDelivery(
    IIdempotencyStore dedupe,
    IMemberNotificationFanoutService push,
    INotificationChannelStore preferences,
    IMoneyMailChannel mail,
    ILogger<MoneyNotificationDelivery> logger)
{
    public async Task DeliverAsync(MoneyNotification notification, CancellationToken ct)
    {
        string pushOutcome = "failed", emailOutcome = "skipped";
        try
        {
            var result = await push.SendPushAlertAsync(notification.UserId, NotificationAlertCategory.Money,
                new WebPushNotificationPayload(notification.Title, notification.Body, notification.Url), ct);
            pushOutcome = result.Sent > 0 ? "sent" : result.SkippedDisabledOrQuiet ? "skipped" : "none";
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Money notification {EventKey} push was lost.", notification.EventKey);
        }
        try
        {
            if (mail.SendsMail && (await preferences.GetPreferencesAsync(notification.UserId, ct)).EmailEnabled)
                emailOutcome = await mail.TrySendAsync(notification.UserId, notification.Kind, notification.Title, notification.Body, ct)
                    ? "sent" : "not_sent";
        }
        catch (Exception exception)
        {
            emailOutcome = "failed";
            logger.LogError(exception, "Money notification {EventKey} email was lost.", notification.EventKey);
        }
        try { await dedupe.CompleteAsync(MoneyEventNotifier.ClaimKey(notification.EventKey), $"push={pushOutcome};email={emailOutcome}", ct); }
        catch (Exception exception) { logger.LogWarning(exception, "Money notification {EventKey} outcome was not recorded.", notification.EventKey); }
    }
}

/// <summary>Drains the queue on its own token (not the request's) with a 10 s budget per message.</summary>
public sealed class MoneyNotificationDispatcher(
    IMoneyNotificationQueue queue,
    IServiceScopeFactory scopes,
    ILogger<MoneyNotificationDispatcher> logger) : BackgroundService
{
    public static readonly TimeSpan SendBudget = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var notification in queue.Reader.ReadAllAsync(stoppingToken))
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(SendBudget);
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<MoneyNotificationDelivery>().DeliverAsync(notification, budget.Token);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "Money notification {EventKey} was lost.", notification.EventKey);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
