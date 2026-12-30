using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AZOA.WebAPI.Providers.Stripe;

namespace AZOA.WebAPI.Tests.Fiat.FakeStripe;

/// <summary>Raw form-POST / GET helpers for asserting the fake's wire shapes directly.</summary>
public static class FakeStripeClientExtensions
{
    /// <summary>POSTs a form body (optionally with an Idempotency-Key) and parses the JSON answer.</summary>
    public static async Task<(HttpStatusCode Status, JsonElement Body)> PostFormAsync(
        this HttpClient client, string path, string? idempotencyKey, params (string Name, string Value)[] form)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, FakeStripeHandler.BaseUrl + path)
        {
            Content = new FormUrlEncodedContent(form.Select(pair => new KeyValuePair<string, string>(pair.Name, pair.Value))),
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", FakeStripeHandler.SecretKey);
        if (idempotencyKey is not null)
            message.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        return await SendAsync(client, message);
    }

    /// <summary>GETs <paramref name="path"/> (including any query) and parses the JSON answer.</summary>
    public static async Task<(HttpStatusCode Status, JsonElement Body)> GetJsonAsync(this HttpClient client, string path)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, FakeStripeHandler.BaseUrl + path);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", FakeStripeHandler.SecretKey);
        return await SendAsync(client, message);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient client, HttpRequestMessage message)
    {
        using var response = await client.SendAsync(message);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }
}

/// <summary>Ready-made gateway requests so each test states only what it varies.</summary>
public static class FakeStripeSamples
{
    public static StripeCheckoutSessionRequest Checkout(string idempotencyKey, long amountMinorUnits = 2500, DateTimeOffset? expiresAt = null)
        => new()
        {
            IntentId = "intent-" + idempotencyKey, AdmissionKey = "admission-" + idempotencyKey, SubjectUserId = "user-1",
            Purpose = "funds-top-up", Currency = "usd", AmountMinorUnits = amountMinorUnits, ProductName = "Funds",
            SuccessUrl = "https://app.test/ok", CancelUrl = "https://app.test/cancel", IdempotencyKey = idempotencyKey,
            ExpiresAt = expiresAt,
        };

    public static StripeTransferRequest Transfer(string idempotencyKey, long amountMinorUnits = 5000, string? payoutId = null)
        => new()
        {
            PayoutId = payoutId ?? Guid.NewGuid().ToString("N"), SubjectUserId = "user-1", ConnectedAccountId = "acct_fake1",
            AmountMinorUnits = amountMinorUnits, Currency = "usd", IdempotencyKey = idempotencyKey,
        };

    /// <summary>Creates a settled (captured) PaymentIntent directly and returns its id.</summary>
    public static async Task<string> SettledPaymentIntentAsync(HttpClient client, long amount = 1000)
    {
        var (_, body) = await client.PostFormAsync("/v1/payment_intents", null,
            ("amount", amount.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("currency", "usd"), ("confirm", "true"));
        return body.GetProperty("id").GetString()!;
    }
}
