// SPDX-License-Identifier: UNLICENSED
// GET /v1/account: which account a key belongs to; see Services/Commerce/Credentials/AGENTS.md §account-check.

using System.Net.Http.Headers;
using System.Text.Json;
using AZOA.WebAPI.Providers.Stripe;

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
            switch (CommerceStripeErrors.Classify((int)response.StatusCode, null))
            {
                case CommerceStripeErrorKind.KeyRejected: return new(CommerceAccountProbeOutcome.Rejected);
                case CommerceStripeErrorKind.PermissionDenied or CommerceStripeErrorKind.ConnectedAccountRejected: return new(CommerceAccountProbeOutcome.PermissionDenied);
            }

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

public enum CommerceStripeErrorKind
{
    None,
    KeyRejected,
    PermissionDenied,
    ConnectedAccountRejected,
}

/// <summary>Classifies Stripe errors by HTTP status and structured <c>error.code</c>; the message is never read (AGENTS.md §stripe-errors).</summary>
public static class CommerceStripeErrors
{
    /// <summary><c>error.code</c> Stripe returns with 403 when the key cannot access the account in <c>Stripe-Account</c> or the path.</summary>
    public const string AccountInvalidCode = "account_invalid";

    /// <summary>401 = no valid key; 403 + <c>account_invalid</c> = connected-account access; any other 403 = missing permission.</summary>
    public static CommerceStripeErrorKind Classify(int statusCode, string? errorCode) => statusCode switch
    {
        401 => CommerceStripeErrorKind.KeyRejected,
        403 when errorCode == AccountInvalidCode => CommerceStripeErrorKind.ConnectedAccountRejected,
        403 => CommerceStripeErrorKind.PermissionDenied,
        _ => CommerceStripeErrorKind.None,
    };

    /// <summary>The structured <c>error.code</c> of a Stripe error body, or null.</summary>
    public static string? ErrorCode(string? body)
    {
        if (string.IsNullOrEmpty(body)) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("code", out var code)
                && code.ValueKind == JsonValueKind.String ? code.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
