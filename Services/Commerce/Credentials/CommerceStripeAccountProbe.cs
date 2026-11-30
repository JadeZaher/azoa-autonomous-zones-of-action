// SPDX-License-Identifier: UNLICENSED
// GET /v1/account: which account a key belongs to; see Services/Commerce/Credentials/AGENTS.md §account-check.

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AZOA.WebAPI.Providers.Fiat;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Asks Stripe which account a key belongs to.</summary>
public interface ICommerceStripeAccountProbe
{
    Task<CommerceAccountProbeResult> AccountOfAsync(StripeCredentials credentials, CancellationToken ct);
}

public enum CommerceAccountProbeOutcome
{
    Account,
    Rejected,
    PermissionDenied,
    Unavailable,
}

/// <summary>Outcome of one probe; carries the account id only.</summary>
public readonly record struct CommerceAccountProbeResult(CommerceAccountProbeOutcome Outcome, string? AccountId = null);

/// <summary>HTTP probe on the shared <c>stripe</c> client. Never logs the request or the key.</summary>
public sealed class CommerceStripeAccountProbe(IHttpClientFactory httpClientFactory) : ICommerceStripeAccountProbe
{
    public async Task<CommerceAccountProbeResult> AccountOfAsync(StripeCredentials credentials, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(credentials.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, credentials.ApiBaseUrl.TrimEnd('/') + "/v1/account");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.SecretKey);
            request.Headers.TryAddWithoutValidation("Stripe-Version", StripeGateway.ApiVersion);
            var client = httpClientFactory.CreateClient(StripeGateway.HttpClientName);
            using var response = await client.SendAsync(request, timeout.Token);
            if (response.StatusCode == HttpStatusCode.Forbidden
                && CommerceStripeErrors.IsPermissionError(await response.Content.ReadAsStringAsync(timeout.Token)))
                return new(CommerceAccountProbeOutcome.PermissionDenied);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(CommerceAccountProbeOutcome.Rejected);
            if (!response.IsSuccessStatusCode) return new(CommerceAccountProbeOutcome.Unavailable);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token));
            return body.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                ? new(CommerceAccountProbeOutcome.Account, id.GetString())
                : new(CommerceAccountProbeOutcome.Unavailable);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return new(CommerceAccountProbeOutcome.Unavailable);
        }
    }
}

/// <summary>Classifies Stripe error bodies without logging them.</summary>
public static class CommerceStripeErrors
{
    /// <summary>A restricted key missing a permission answers 403 with a message about permissions; that is not a revoked key.</summary>
    public static bool IsPermissionError(string? body)
    {
        if (string.IsNullOrEmpty(body)) return false;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                && message.GetString()!.Contains("permission", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
