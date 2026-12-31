// SPDX-License-Identifier: UNLICENSED

using System.Net;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AZOA.WebAPI.Tests.Fiat;

/// <summary>
/// The wire shapes this node sends to Stripe, checked against FakeStripe (which refuses what real Stripe refused on the
/// Escherbridge platform): the managed-risk connected account, and the <c>eb_brand</c> stamp on every create.
/// </summary>
public sealed class StripeBrandAndAccountShapeTests
{
    private static readonly string[] UnstampedPostPaths = ["account_links", "expire"];

    [Fact]
    public async Task The_connected_account_create_sends_the_managed_risk_shape_and_Stripe_accepts_it()
    {
        var stripe = new FakeStripeHandler();
        var connect = new StripeConnectGateway(stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);

        var created = await connect.CreateConnectedAccountAsync(Stamping(stripe), AccountRequest("key-1"));

        created.IsError.Should().BeFalse(created.Message);
        var sent = stripe.CallsTo(HttpMethod.Post, "/v1/accounts").Single();
        sent.Form.Select(pair => pair.Key).Should().NotContain("type", "Stripe refuses the legacy type field on this platform");
        sent.FormValue("controller[losses][payments]").Should().Be("stripe");
        sent.FormValue("controller[fees][payer]").Should().Be("application");
        sent.FormValue("controller[requirement_collection]").Should().Be("stripe");
        sent.FormValue("controller[stripe_dashboard][type]").Should().Be("express");
        sent.FormValue("capabilities[transfers][requested]").Should().Be("true");
        sent.Form.Select(pair => pair.Key).Should().NotContain(
            "capabilities[card_payments][requested]",
            "unit-rail connected accounts request transfers only");
        sent.FormValue("settings[payouts][schedule][interval]").Should().Be("manual");
        // What Stripe reports back for this shape: no legacy type, application-controlled.
        created.Result!.AccountType.Should().Be("none");
        created.Result.ControllerType.Should().Be("application");
        created.Result.PayoutSchedule.Should().Be("manual");
    }

    [Fact]
    public async Task Stripe_refuses_a_legacy_type_or_a_platform_that_collects_losses()
    {
        var stripe = new FakeStripeHandler();
        using var client = stripe.CreateClient();

        var (legacyStatus, legacy) = await client.PostFormAsync("/v1/accounts", null, ("type", "express"), ("country", "US"));
        var (platformLossesStatus, _) = await client.PostFormAsync("/v1/accounts", null,
            ("country", "US"), ("controller[losses][payments]", "application"));

        legacyStatus.Should().Be(HttpStatusCode.BadRequest);
        legacy.GetProperty("error").GetProperty("message").GetString().Should().Be(FakeStripeHandler.LegacyAccountShapeRefusal);
        platformLossesStatus.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Every_create_the_gateways_send_carries_the_brand_stamp()
    {
        var stripe = new FakeStripeHandler();
        var checkout = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);
        var connect = new StripeConnectGateway(stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);
        var credentials = Stamping(stripe);
        using var client = stripe.CreateClient();

        var session = await checkout.CreateCheckoutSessionAsync(credentials, FakeStripeSamples.Checkout("stamp-checkout"));
        await checkout.ExpireCheckoutSessionAsync(credentials, session.Result!.SessionId, "stamp-expire");
        var paymentIntent = await FakeStripeSamples.SettledPaymentIntentAsync(client);
        await checkout.CreateRefundAsync(credentials, paymentIntent, 100, "stamp-intent", "stamp-refund");
        var account = await connect.CreateConnectedAccountAsync(credentials, AccountRequest("stamp-account"));
        await connect.CreateAccountLinkAsync(credentials, new StripeAccountLinkRequest
        {
            AccountId = account.Result!.AccountId, RefreshUrl = "https://app.test/refresh", ReturnUrl = "https://app.test/return",
        });
        await connect.ConfigureManualPayoutsAsync(credentials, account.Result.AccountId);
        var transfer = await connect.CreatePayoutTransferAsync(credentials, FakeStripeSamples.Transfer("stamp-transfer"));
        await connect.ReverseTransferAsync(credentials, transfer.Result!.TransferId, 100, "stamp-payout", "stamp-reversal");
        await connect.CreateBankPayoutAsync(credentials, FakeStripeSamples.Transfer("stamp-bank-payout"));

        // The raw PaymentIntent create above is the test's own setup, not a node create.
        var nodeCreates = stripe.Calls
            .Where(call => call.Method == HttpMethod.Post && call.Path != "/v1/payment_intents"
                && !UnstampedPostPaths.Any(fragment => call.Path.Contains(fragment, StringComparison.Ordinal)) && call.Path != $"/v1/accounts/{account.Result.AccountId}")
            .ToList();
        nodeCreates.Select(call => call.Path).Should().BeEquivalentTo(
            "/v1/checkout/sessions", "/v1/refunds", "/v1/accounts", "/v1/transfers", $"/v1/transfers/{transfer.Result.TransferId}/reversals", "/v1/payouts");
        foreach (var call in nodeCreates)
        {
            call.FormValue("metadata[eb_brand]").Should().Be("azoa", $"POST {call.Path} must be stamped");
            call.FormValue("metadata[eb_kind]").Should().NotBeNullOrWhiteSpace($"POST {call.Path} must name its kind");
            call.FormValue("metadata[eb_ref]").Should().NotBeNullOrWhiteSpace($"POST {call.Path} must reference its own row");
        }
    }

    [Fact]
    public async Task A_checkout_and_the_payment_it_creates_are_both_stamped()
    {
        var stripe = new FakeStripeHandler();
        var checkout = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);
        using var client = stripe.CreateClient();

        var session = await checkout.CreateCheckoutSessionAsync(Stamping(stripe), FakeStripeSamples.Checkout("own-checkout"));
        stripe.CompleteCheckoutSession(session.Result!.SessionId);

        var intentId = stripe.CallsTo(HttpMethod.Post, "/v1/checkout/sessions").Single().FormValue("client_reference_id");
        var (_, paid) = await client.GetJsonAsync($"/v1/checkout/sessions/{session.Result.SessionId}");
        var (_, paymentIntent) = await client.GetJsonAsync($"/v1/payment_intents/{paid.GetProperty("payment_intent").GetString()}");
        var metadata = paymentIntent.GetProperty("metadata");
        metadata.GetProperty("eb_brand").GetString().Should().Be("azoa");
        metadata.GetProperty("eb_kind").GetString().Should().Be("checkout");
        metadata.GetProperty("eb_ref").GetString().Should().Be(intentId);
    }

    [Fact]
    public async Task A_refused_account_create_logs_Stripes_machine_fields_but_never_its_free_text_or_a_key()
    {
        const string body = """{"error":{"type":"invalid_request_error","code":"parameter_invalid_empty","param":"country","decline_code":"none_given","message":"Bad request for jane@example.test using sk_test_SECRETKEY123 and bank 000123456789","doc_url":"https://stripe.test/secret-body-marker"}}""";
        using var client = new HttpClient(new FixedResponse(HttpStatusCode.BadRequest, body));
        var logger = new CapturingLogger();
        var connect = new StripeConnectGateway(new SingleClientFactory(client), logger);

        var result = await connect.CreateConnectedAccountAsync(
            new StripeCredentials("https://api.stripe.test", "sk_test_fixture", TimeSpan.FromSeconds(5), StampBrand: true), AccountRequest("log-key"));

        result.IsError.Should().BeTrue();
        var line = logger.Lines.Should().ContainSingle(entry => entry.Contains("refused an attempt to open a payout account")).Which;
        line.Should().Contain("invalid_request_error").And.Contain("parameter_invalid_empty").And.Contain("country").And.Contain("none_given");
        line.Should().NotContain("jane@example.test").And.NotContain("000123456789").And.NotContain("SECRETKEY123")
            .And.NotContain("secret-body-marker").And.NotContain("sk_test_fixture");
    }

    private static StripeCredentials Stamping(FakeStripeHandler stripe) => stripe.Credentials with { StampBrand = true };

    private static StripeConnectedAccountRequest AccountRequest(string key) => new()
    {
        SubjectUserId = Guid.NewGuid().ToString("N"), ClaimId = Guid.NewGuid().ToString("N"), Country = "US", IdempotencyKey = key,
    };

    private sealed class FixedResponse(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class CapturingLogger : ILogger<StripeConnectGateway>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
