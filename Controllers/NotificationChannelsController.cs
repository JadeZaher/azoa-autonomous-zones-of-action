// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Webhooks;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

[ApiController]
[Route("api/notification-channels")]
[Authorize(Policy = "FirstPartyLogin")]
public sealed class NotificationChannelsController(
    INotificationChannelStore store,
    IMemberNotificationFanoutService fanout,
    IOutboundEmailSender emailSender,
    WebPushOptions webPushOptions,
    WebhookSsrfGuard ssrfGuard) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(User, out var userId))
            return Unauthorized(new { error = "Sign in to manage notification channels." });

        var prefs = await store.GetPreferencesAsync(userId, ct);
        var subscriptions = await store.ListPushSubscriptionsAsync(userId, ct);
        var hasVapidKeys = webPushOptions.TryGetKeys(out _, out _, out _);

        return Ok(new NotificationChannelsStateResponse(
            EmailConfigured: emailSender.SendsMail,
            EmailProvider: emailSender.ProviderName,
            WebPushConfigured: hasVapidKeys,
            VapidPublicKey: hasVapidKeys ? webPushOptions.VapidPublicKey : null,
            Preferences: ToPreferenceDto(prefs),
            PushSubscriptions: subscriptions.Select(ToSubscriptionSummary).ToList()));
    }

    [HttpPatch("preferences")]
    public async Task<IActionResult> UpdatePreferences(
        [FromBody] UpdateNotificationPreferencesRequest? request,
        CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(User, out var userId))
            return Unauthorized(new { error = "Sign in to update notification preferences." });

        if (request is null)
            return BadRequest(new { error = "Request body is required." });

        var existing = await store.GetPreferencesAsync(userId, ct);

        int? nextStart = existing.QuietHoursStartUtc;
        int? nextEnd = existing.QuietHoursEndUtc;
        if (request.ClearQuietHours == true)
        {
            nextStart = null;
            nextEnd = null;
        }
        else if (request.QuietHoursStartUtc is not null || request.QuietHoursEndUtc is not null)
        {
            if (request.QuietHoursStartUtc is null || request.QuietHoursEndUtc is null)
                return BadRequest(new { error = "Both quietHoursStartUtc and quietHoursEndUtc are required when enabling quiet hours." });

            if (request.QuietHoursStartUtc < 0 || request.QuietHoursStartUtc > 23 ||
                request.QuietHoursEndUtc < 0 || request.QuietHoursEndUtc > 23)
            {
                return BadRequest(new { error = "Quiet hours must be integers from 0 to 23 UTC." });
            }

            if (request.QuietHoursStartUtc == request.QuietHoursEndUtc)
                return BadRequest(new { error = "Quiet hours start and end cannot be the same hour." });

            nextStart = request.QuietHoursStartUtc;
            nextEnd = request.QuietHoursEndUtc;
        }

        var updated = new UserNotificationPreference
        {
            Id = userId.ToString("N"),
            UserId = userId.ToString("N"),
            EmailEnabled = request.EmailEnabled ?? existing.EmailEnabled,
            WebPushEnabled = request.WebPushEnabled ?? existing.WebPushEnabled,
            SecurityAlertsEmail = request.SecurityAlertsEmail ?? existing.SecurityAlertsEmail,
            WorkflowUpdatesPush = request.WorkflowUpdatesPush ?? existing.WorkflowUpdatesPush,
            QuietHoursStartUtc = nextStart,
            QuietHoursEndUtc = nextEnd,
        };

        var saved = await store.UpsertPreferencesAsync(updated, ct);
        return Ok(new { preferences = ToPreferenceDto(saved) });
    }

    private static readonly string[] PushServiceExactHosts = ["fcm.googleapis.com", "updates.push.services.mozilla.com", "web.push.apple.com"];
    private static readonly string[] PushServiceHostSuffixes = [".push.services.mozilla.com", ".push.apple.com", ".notify.windows.com"];

    /// <summary>Real Web Push services only (FCM, Mozilla, Apple, WNS); mirrors NEOS engagement_providers.validate_push_shape.</summary>
    internal static bool IsKnownPushServiceHost(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        return PushServiceExactHosts.Contains(host)
            || PushServiceHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal) && host != suffix[1..]);
    }

    [HttpPost("push-subscriptions")]
    [EnableRateLimiting("financial")]
    public async Task<IActionResult> RegisterPushSubscription(
        [FromBody] RegisterPushSubscriptionRequest? request,
        CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(User, out var userId))
            return Unauthorized(new { error = "Sign in to register a push subscription." });

        if (request is null || string.IsNullOrWhiteSpace(request.Endpoint))
            return BadRequest(new { error = "Push subscription endpoint is required." });

        var endpoint = request.Endpoint.Trim();
        if (!ssrfGuard.IsAllowed(endpoint, out var ssrfReason))
            return BadRequest(new { error = $"Invalid push endpoint: {ssrfReason}" });

        if (!IsKnownPushServiceHost(endpoint))
            return BadRequest(new { error = "Invalid push endpoint: host is not a supported Web Push service." });

        if (!WebPushOptions.TryDecodeBase64Url(request.P256dh, out var p256dhBytes) ||
            p256dhBytes.Length != 65 || p256dhBytes[0] != 0x04)
        {
            return BadRequest(new { error = "Push key p256dh must be a valid 65-byte uncompressed P-256 base64url key." });
        }

        if (!WebPushOptions.TryDecodeBase64Url(request.Auth, out var authBytes) || authBytes.Length != 16)
            return BadRequest(new { error = "Push key auth must be a valid 16-byte base64url secret." });

        var saved = await store.UpsertPushSubscriptionAsync(
            userId,
            endpoint,
            request.P256dh!.Trim(),
            request.Auth!.Trim(),
            Request.Headers.UserAgent.FirstOrDefault(),
            ct);

        return CreatedAtAction(nameof(Get), new { subscription = ToSubscriptionSummary(saved) });
    }

    [HttpDelete("push-subscriptions/{subscriptionId}")]
    public async Task<IActionResult> DeletePushSubscription(string subscriptionId, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(User, out var userId))
            return Unauthorized(new { error = "Sign in to remove a push subscription." });

        var deleted = await store.DeletePushSubscriptionAsync(userId, subscriptionId, ct);
        if (!deleted)
            return NotFound(new { error = "Push subscription not found." });

        return Ok(new { deleted = true, id = subscriptionId });
    }

    [HttpPost("push-subscriptions/unsubscribe")]
    public async Task<IActionResult> UnsubscribeByEndpoint(
        [FromBody] UnsubscribePushSubscriptionRequest? request,
        CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(User, out var userId))
            return Unauthorized(new { error = "Sign in to remove a push subscription." });

        if (request is null || string.IsNullOrWhiteSpace(request.Endpoint))
            return BadRequest(new { error = "Push subscription endpoint is required." });

        var subscriptionId = SurrealNotificationChannelStore.ComputeSubscriptionId(
            userId.ToString("N"),
            request.Endpoint.Trim());
        var deleted = await store.DeletePushSubscriptionAsync(userId, subscriptionId, ct);
        return Ok(new { deleted, id = subscriptionId });
    }

    [HttpPost("push-subscriptions/test")]
    [EnableRateLimiting("financial")]
    public async Task<IActionResult> SendTestPush(CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(User, out var userId))
            return Unauthorized(new { error = "Sign in to send a test push notification." });

        if (!webPushOptions.IsConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Web Push VAPID keys are not configured on this node." });

        var result = await fanout.SendPushAlertAsync(
            userId,
            NotificationAlertCategory.Test,
            new WebPushNotificationPayload(
                Title: "AZOA push notifications active",
                Body: "Test notification delivered from AZOA.",
                Url: "/settings"),
            ct);

        return Ok(result);
    }

    private static NotificationPreferencesDto ToPreferenceDto(UserNotificationPreference p) => new(
        p.EmailEnabled,
        p.WebPushEnabled,
        p.SecurityAlertsEmail,
        p.WorkflowUpdatesPush,
        p.QuietHoursStartUtc,
        p.QuietHoursEndUtc,
        p.UpdatedAt);

    private static PushSubscriptionSummaryDto ToSubscriptionSummary(PushSubscriptionRecord s)
    {
        var host = Uri.TryCreate(s.Endpoint, UriKind.Absolute, out var uri) ? uri.Host : "unknown";
        var suffix = s.Endpoint.Length > 6 ? s.Endpoint[^6..] : s.Endpoint;
        return new PushSubscriptionSummaryDto(
            s.Id,
            host,
            $"https://{host}/…{suffix}",
            s.UserAgent,
            s.CreatedAt,
            s.LastSuccessAt,
            s.FailureCount);
    }
}

public sealed record UpdateNotificationPreferencesRequest(
    bool? EmailEnabled = null,
    bool? WebPushEnabled = null,
    bool? SecurityAlertsEmail = null,
    bool? WorkflowUpdatesPush = null,
    int? QuietHoursStartUtc = null,
    int? QuietHoursEndUtc = null,
    bool? ClearQuietHours = null);

public sealed record RegisterPushSubscriptionRequest(
    string? Endpoint,
    string? P256dh,
    string? Auth);

public sealed record UnsubscribePushSubscriptionRequest(
    string? Endpoint);

public sealed record NotificationPreferencesDto(
    bool EmailEnabled,
    bool WebPushEnabled,
    bool SecurityAlertsEmail,
    bool WorkflowUpdatesPush,
    int? QuietHoursStartUtc,
    int? QuietHoursEndUtc,
    DateTimeOffset UpdatedAt);

public sealed record PushSubscriptionSummaryDto(
    string Id,
    string EndpointHost,
    string EndpointPreview,
    string? UserAgent,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastSuccessAt,
    int FailureCount);

public sealed record NotificationChannelsStateResponse(
    bool EmailConfigured,
    string EmailProvider,
    bool WebPushConfigured,
    string? VapidPublicKey,
    NotificationPreferencesDto Preferences,
    IReadOnlyList<PushSubscriptionSummaryDto> PushSubscriptions);
