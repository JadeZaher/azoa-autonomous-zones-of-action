using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AZOA.WebAPI.Models;
using Microsoft.AspNetCore.DataProtection;

namespace AZOA.WebAPI.Services.Auth;

/// <summary>A message handed to a mail provider; <see cref="Id"/> is the root of the provider idempotency key.</summary>
public sealed record OutboundEmail(Guid Id, string Kind, string To, string Subject, string Text, string Html);

public enum EmailDispatchStatus { NotSent, Sent, Failed }

/// <summary>Typed outcome of one dispatch; never carries a body, address or key.</summary>
public sealed record EmailDispatchResult(EmailDispatchStatus Status, string Provider, string? ProviderMessageId = null,
    string? ErrorCode = null, int Attempts = 0);

/// <summary>Prepares protected email delivery for the transactional operator outbox and, with a real provider, sends it.</summary>
public interface IOutboundEmailSender
{
    string Prepare(MemberHandoffDelivery message);
    MemberHandoffDelivery Read(string protectedMessage);

    /// <summary>True when <see cref="SendAsync"/> reaches a real provider.</summary>
    bool SendsMail { get; }
    string ProviderName { get; }
    Task<EmailDispatchResult> SendAsync(OutboundEmail email, CancellationToken ct);
}

/// <summary>Records email for operator delivery; sends no external message.</summary>
public sealed class ProtectedStubEmailSender(IDataProtectionProvider provider) : IOutboundEmailSender
{
    private readonly IDataProtector _protector = provider.CreateProtector("azoa.member-handoff.delivery.v1");
    public string Prepare(MemberHandoffDelivery message)
        => _protector.Protect(System.Text.Json.JsonSerializer.Serialize(message));
    public MemberHandoffDelivery Read(string protectedMessage)
        => System.Text.Json.JsonSerializer.Deserialize<MemberHandoffDelivery>(_protector.Unprotect(protectedMessage))
            ?? throw new InvalidOperationException("The protected delivery is unreadable.");

    public bool SendsMail => false;
    public string ProviderName => EmailOptions.StubProvider;
    public Task<EmailDispatchResult> SendAsync(OutboundEmail email, CancellationToken ct)
        => Task.FromResult(new EmailDispatchResult(EmailDispatchStatus.NotSent, ProviderName));
}

/// <summary>Resend (https://resend.com/docs/api-reference/emails/send-email) over a timed HttpClient with bounded retry.</summary>
public sealed class ResendEmailSender(IDataProtectionProvider provider, IHttpClientFactory httpClients, EmailOptions options,
    ILogger<ResendEmailSender> logger) : IOutboundEmailSender
{
    private readonly ProtectedStubEmailSender _protected = new(provider);
    public string Prepare(MemberHandoffDelivery message) => _protected.Prepare(message);
    public MemberHandoffDelivery Read(string protectedMessage) => _protected.Read(protectedMessage);
    public bool SendsMail => true;
    public string ProviderName => EmailOptions.ResendProvider;

    /// <summary>The same message id always yields the same key, so a retry (ours or the caller's) never double-sends.</summary>
    public static string IdempotencyKey(OutboundEmail email) => $"azoa-{email.Kind}-{email.Id:N}";

    public async Task<EmailDispatchResult> SendAsync(OutboundEmail email, CancellationToken ct)
    {
        var attempts = 0;
        string error = "unavailable";
        while (attempts < options.MaxAttempts)
        {
            attempts++;
            TimeSpan? retryAfter = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "emails") { Content = JsonContent.Create(Payload(email)) };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ResendApiKey);
                request.Headers.TryAddWithoutValidation("Idempotency-Key", IdempotencyKey(email));
                using var response = await httpClients.CreateClient(EmailOptions.ResendClientName).SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                {
                    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    var id = body.RootElement.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
                    return new EmailDispatchResult(EmailDispatchStatus.Sent, ProviderName, id, null, attempts);
                }
                var status = (int)response.StatusCode;
                error = "http_" + status;
                if (!(response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.Conflict || status >= 500))
                    return new EmailDispatchResult(EmailDispatchStatus.Failed, ProviderName, null, error, attempts);
                retryAfter = response.Headers.RetryAfter?.Delta;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
            {
                error = exception is TaskCanceledException ? "timeout" : "transport";
            }
            if (attempts >= options.MaxAttempts) break;
            var delay = retryAfter is { } hinted && hinted <= TimeSpan.FromSeconds(10)
                ? hinted : TimeSpan.FromMilliseconds(options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempts - 1));
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        }
        logger.LogWarning("Resend dispatch of {Kind} mail {MessageId} to {Recipient} failed after {Attempts} attempts: {Error}",
            email.Kind, email.Id, EmailOptions.Mask(email.To), attempts, error);
        return new EmailDispatchResult(EmailDispatchStatus.Failed, ProviderName, null, error, attempts);
    }

    private Dictionary<string, object> Payload(OutboundEmail email)
    {
        var payload = new Dictionary<string, object>
        {
            ["from"] = options.From!, ["to"] = new[] { email.To }, ["subject"] = email.Subject,
            ["html"] = email.Html, ["text"] = email.Text,
        };
        if (options.ReplyTo is not null) payload["reply_to"] = new[] { options.ReplyTo };
        return payload;
    }
}
