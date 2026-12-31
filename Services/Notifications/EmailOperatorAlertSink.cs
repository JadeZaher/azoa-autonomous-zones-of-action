// SPDX-License-Identifier: UNLICENSED

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AZOA.WebAPI.Services.Auth;

namespace AZOA.WebAPI.Services.Notifications;

/// <summary>
/// <see cref="IOperatorAlertSink"/> backed by the singleton <see cref="IOutboundEmailSender"/>.
/// No-ops cleanly when <c>Alerts:OperatorEmail</c> is unset, enforces a bounded per-key cooldown,
/// and never throws on transport failures.
/// </summary>
public sealed class EmailOperatorAlertSink(
    IOutboundEmailSender emailSender,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<EmailOperatorAlertSink> logger) : IOperatorAlertSink
{
    public const string OperatorEmailConfigKey = "Alerts:OperatorEmail";
    public const string CooldownMinutesConfigKey = "Alerts:CooldownMinutes";
    public const int DefaultCooldownMinutes = 15;
    public const int MaxTrackedKeys = 500;

    private readonly object _cooldownGate = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSentByKey = new(StringComparer.Ordinal);
    private int _loggedMissingRecipient;

    /// <inheritdoc />
    public async Task SendAsync(OperatorAlert alert, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(alert);

        var recipient = configuration[OperatorEmailConfigKey]?.Trim();
        if (string.IsNullOrWhiteSpace(recipient))
        {
            if (Interlocked.Exchange(ref _loggedMissingRecipient, 1) == 0)
            {
                logger.LogWarning(
                    "Operator email alerts are disabled because {ConfigKey} is not configured.",
                    OperatorEmailConfigKey);
            }
            return;
        }

        var key = string.IsNullOrWhiteSpace(alert.Key) ? "unknown" : alert.Key.Trim();
        var severity = string.IsNullOrWhiteSpace(alert.Severity) ? "warning" : alert.Severity.Trim().ToLowerInvariant();
        var title = string.IsNullOrWhiteSpace(alert.Title) ? "AZOA operator alert" : alert.Title.Trim();
        var summary = alert.Summary?.Trim() ?? string.Empty;

        var now = clock.GetUtcNow();
        var cooldown = ReadCooldown();
        if (!TryReserveCooldownSlot(key, now, cooldown))
            return;

        var subject = $"[AZOA][{severity.ToUpperInvariant()}] {title}";
        var text = $"Severity: {severity}\nAlert Key: {key}\nTimestamp: {now:O}\n\n{summary}";
        var html =
            $"<p><strong>Severity:</strong> {WebUtility.HtmlEncode(severity)}<br/>" +
            $"<strong>Alert Key:</strong> <code>{WebUtility.HtmlEncode(key)}</code><br/>" +
            $"<strong>Timestamp:</strong> {WebUtility.HtmlEncode(now.ToString("O"))}</p>" +
            $"<p>{WebUtility.HtmlEncode(summary)}</p>";

        var message = new OutboundEmail(
            Id: Guid.NewGuid(),
            Kind: "operator-alert",
            To: recipient,
            Subject: subject,
            Text: text,
            Html: html);

        try
        {
            var result = await emailSender.SendAsync(message, ct);
            if (result.Status == EmailDispatchStatus.Failed)
            {
                logger.LogWarning(
                    "Operator alert {AlertKey} ({Severity}) failed to dispatch via {Provider}: {ErrorCode}",
                    key, severity, result.Provider, result.ErrorCode ?? "unknown");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or TimeoutException or JsonException)
        {
            logger.LogWarning(
                "Operator alert {AlertKey} ({Severity}) dispatch threw {ErrorType}.",
                key, severity, ex.GetType().Name);
        }
    }

    private TimeSpan ReadCooldown()
    {
        var raw = configuration[CooldownMinutesConfigKey];
        if (int.TryParse(raw, out var minutes) && minutes > 0)
            return TimeSpan.FromMinutes(minutes);
        return TimeSpan.FromMinutes(DefaultCooldownMinutes);
    }

    private bool TryReserveCooldownSlot(string key, DateTimeOffset now, TimeSpan cooldown)
    {
        lock (_cooldownGate)
        {
            if (_lastSentByKey.TryGetValue(key, out var lastSent) && now - lastSent < cooldown)
                return false;

            if (!_lastSentByKey.ContainsKey(key) && _lastSentByKey.Count >= MaxTrackedKeys)
            {
                EvictExpiredThenOldest(now, cooldown);
            }

            _lastSentByKey[key] = now;
            return true;
        }
    }

    private void EvictExpiredThenOldest(DateTimeOffset now, TimeSpan cooldown)
    {
        foreach (var entry in _lastSentByKey)
        {
            if (now - entry.Value >= cooldown)
                _lastSentByKey.TryRemove(entry.Key, out _);
        }

        while (_lastSentByKey.Count >= MaxTrackedKeys)
        {
            string? oldestKey = null;
            var oldestTime = DateTimeOffset.MaxValue;
            foreach (var entry in _lastSentByKey)
            {
                if (entry.Value < oldestTime)
                {
                    oldestTime = entry.Value;
                    oldestKey = entry.Key;
                }
            }

            if (oldestKey is null)
                break;
            _lastSentByKey.TryRemove(oldestKey, out _);
        }
    }
}
