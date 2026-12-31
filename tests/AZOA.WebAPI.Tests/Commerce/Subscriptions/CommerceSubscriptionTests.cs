// SPDX-License-Identifier: UNLICENSED

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Subscriptions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AZOA.WebAPI.Tests.Commerce.Subscriptions;

public sealed class CommerceSubscriptionTests
{
    private const string SubProductId = "creator-club";
    private const string BindingId = "commerce_credential_binding:bind_sub_1";
    private const string PlatformAccountId = "acct_platform_test";

    [Fact]
    public async Task CreateCheckout_creates_customer_and_subscription_session_with_connect_split()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Post && path == "/v1/customers")
                return JsonResponse("""{"id":"cus_123","email":"fan@example.test","name":"Fan One","livemode":false,"metadata":{}}""");
            if (method == HttpMethod.Post && path == "/v1/checkout/sessions")
                return JsonResponse("""{"id":"cs_sub_123","url":"https://checkout.stripe.test/c/pay/cs_sub_123","customer":"cus_123","status":"open","payment_status":"unpaid","livemode":false,"metadata":{}}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetSubProductAsync(SubProductId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeSubProduct(allowedOrigins: """["https://app.example.test"]"""));
        store.Setup(s => s.GetPayeeAsync("payee_artist_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommercePayee
            {
                Id = "payee_artist_1",
                SubProductId = SubProductId,
                Environment = "test",
                BindingId = BindingId,
                Subject = "artist-1",
                Kind = "seller",
                Status = "active",
                ConnectedAccountId = "commerce_connected_account:ca_1",
            });
        store.Setup(s => s.GetConnectedAccountAsync("commerce_connected_account:ca_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommerceConnectedAccount
            {
                Id = "ca_1",
                StripeAccountId = "acct_artist_1",
            });

        var resolver = CreateResolver(CommerceCredentialPurpose.NewWork);
        var service = new CommerceSubscriptionService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var result = await service.CreateCheckoutAsync(SubProductId, new CreateCommerceSubscriptionCheckoutRequest(
            Environment: "test",
            CustomerEmail: "fan@example.test",
            CustomerName: "Fan One",
            ExternalCustomerId: "user-42",
            ExternalReferenceId: "membership-tier-gold",
            ProductName: "Gold Membership",
            UnitAmountMinor: 1500,
            Currency: "USD",
            SuccessUrl: "https://app.example.test/success",
            CancelUrl: "https://app.example.test/cancel",
            PayeeId: "payee_artist_1",
            PlatformFeeBps: 850,
            IdempotencyKey: "sub-req-1"));

        result.IsError.Should().BeFalse();
        result.Result!.CheckoutSessionId.Should().Be("cs_sub_123");
        result.Result.CheckoutUrl.Should().Be("https://checkout.stripe.test/c/pay/cs_sub_123");
        result.Result.StripeCustomerId.Should().Be("cus_123");
        result.Result.SubscriptionIntentId.Should().StartWith("subint_");

        requests.Should().HaveCount(2);
        requests[0].Path.Should().Be("/v1/customers");
        requests[0].IdempotencyKey.Should().Be("azoa-cx-cust-sub-req-1");
        requests[0].Body.Should().Contain("metadata%5Bazoa_tenant%5D=creator-club");

        requests[1].Path.Should().Be("/v1/checkout/sessions");
        requests[1].IdempotencyKey.Should().Be("azoa-cx-subchk-sub-req-1");
        requests[1].Body.Should().Contain("mode=subscription");
        requests[1].Body.Should().Contain("subscription_data%5Btransfer_data%5D%5Bdestination%5D=acct_artist_1");
        requests[1].Body.Should().Contain("subscription_data%5Bapplication_fee_percent%5D=8.5");
        requests[1].Body.Should().Contain("subscription_data%5Bmetadata%5D%5Bazoa_tenant%5D=creator-club");

        store.Verify(s => s.TryCreateSubscriptionAsync(It.Is<CommerceSubscription>(sub =>
            sub.SubProductId == SubProductId
            && sub.StripeCheckoutSessionId == "cs_sub_123"
            && sub.ExternalReferenceId == "membership-tier-gold"
            && sub.AmountMinor == 1500
            && sub.Status == "pending"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateCheckout_rejects_disallowed_return_origin_and_invalid_inputs()
    {
        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetSubProductAsync(SubProductId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeSubProduct(allowedOrigins: """["https://app.example.test"]"""));
        var resolver = CreateResolver(CommerceCredentialPurpose.NewWork);
        var client = new Mock<ICommerceStripeClient>();
        var service = new CommerceSubscriptionService(store.Object, resolver.Object, client.Object);

        var badOrigin = await service.CreateCheckoutAsync(SubProductId, new CreateCommerceSubscriptionCheckoutRequest(
            Environment: "test",
            CustomerEmail: "fan@example.test",
            ExternalCustomerId: "user-42",
            ExternalReferenceId: "ref-1",
            ProductName: "Tier",
            UnitAmountMinor: 500,
            Currency: "USD",
            SuccessUrl: "https://evil.example.test/ok",
            CancelUrl: "https://app.example.test/cancel"));
        badOrigin.IsError.Should().BeTrue();
        badOrigin.Code.Should().Be(AzoaErrorCodes.InvalidRequest);

        var badBps = await service.CreateCheckoutAsync(SubProductId, new CreateCommerceSubscriptionCheckoutRequest(
            Environment: "test",
            CustomerEmail: "fan@example.test",
            ExternalCustomerId: "user-42",
            ExternalReferenceId: "ref-1",
            ProductName: "Tier",
            UnitAmountMinor: 500,
            Currency: "USD",
            SuccessUrl: "https://app.example.test/ok",
            CancelUrl: "https://app.example.test/cancel",
            PlatformFeeBps: 12000));
        badBps.IsError.Should().BeTrue();
        badBps.Code.Should().Be(AzoaErrorCodes.InvalidRequest);
    }

    [Theory]
    [InlineData(true, "POST", "active", true)]
    [InlineData(false, "DELETE", "canceled", false)]
    public async Task Cancel_verifies_ownership_and_cancels_subscription(
        bool atPeriodEnd, string expectedMethod, string expectedStatus, bool expectedCancelAtPeriodEnd)
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/subscriptions/sub_99")
                return JsonResponse("""{"id":"sub_99","status":"active","cancel_at_period_end":false,"current_period_end":1800000000,"livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"creator-club"},"items":{"data":[{"id":"si_1"}]}}""");
            if (method.Method == expectedMethod && path == "/v1/subscriptions/sub_99")
                return JsonResponse($$$"""{"id":"sub_99","status":"{{{expectedStatus}}}","cancel_at_period_end":{{{(expectedCancelAtPeriodEnd ? "true" : "false")}}},"current_period_end":1800000000,"livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"creator-club"},"items":{"data":[{"id":"si_1"}]}}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        var resolver = CreateResolver(CommerceCredentialPurpose.NewWork);
        var service = new CommerceSubscriptionService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var result = await service.CancelAsync(SubProductId, "sub_99", new CancelCommerceSubscriptionRequest("test", atPeriodEnd));

        result.IsError.Should().BeFalse();
        result.Result!.SubscriptionId.Should().Be("sub_99");
        result.Result.CancelAtPeriodEnd.Should().Be(expectedCancelAtPeriodEnd);
        result.Result.Status.Should().Be(expectedStatus);
        requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Cancel_returns_not_found_for_foreign_tenant_subscription()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/subscriptions/sub_foreign")
                return JsonResponse("""{"id":"sub_foreign","status":"active","cancel_at_period_end":false,"livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"other-store"},"items":{"data":[]}}""");
            throw new InvalidOperationException($"Should not mutate foreign subscription: {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        var resolver = CreateResolver(CommerceCredentialPurpose.NewWork);
        var service = new CommerceSubscriptionService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var result = await service.CancelAsync(SubProductId, "sub_foreign", new CancelCommerceSubscriptionRequest("test", true));

        result.IsError.Should().BeTrue();
        result.Code.Should().Be(AzoaErrorCodes.NotFound);
        requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ChangePrice_creates_recurring_price_and_updates_subscription_item()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Get && path == "/v1/subscriptions/sub_55")
                return JsonResponse("""{"id":"sub_55","status":"active","cancel_at_period_end":false,"current_period_end":1800000000,"livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"creator-club"},"items":{"data":[{"id":"si_55","price":{"id":"price_old","product":"prod_1"}}]}}""");
            if (method == HttpMethod.Post && path == "/v1/prices")
                return JsonResponse("""{"id":"price_new","product":"prod_2","unit_amount":2500,"currency":"usd","livemode":false}""");
            if (method == HttpMethod.Post && path == "/v1/subscriptions/sub_55")
                return JsonResponse("""{"id":"sub_55","status":"active","cancel_at_period_end":false,"current_period_end":1802592000,"livemode":false,"metadata":{"azoa_rail":"goods","azoa_tenant":"creator-club"},"items":{"data":[{"id":"si_55","price":{"id":"price_new","product":"prod_2"}}]}}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        var resolver = CreateResolver(CommerceCredentialPurpose.NewWork);
        var service = new CommerceSubscriptionService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var result = await service.ChangePriceAsync(SubProductId, "sub_55", new ChangeCommerceSubscriptionPriceRequest(
            Environment: "test",
            NewProductName: "Platinum Membership",
            NewUnitAmountMinor: 2500,
            Currency: "USD",
            ProrationBehavior: "create_prorations"));

        result.IsError.Should().BeFalse();
        result.Result!.SubscriptionId.Should().Be("sub_55");
        result.Result.ScheduledEffectiveAt.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1802592000));
        requests[1].Body.Should().Contain("unit_amount=2500");
        requests[2].Body.Should().Contain("items%5B0%5D%5Bid%5D=si_55");
        requests[2].Body.Should().Contain("items%5B0%5D%5Bprice%5D=price_new");
        requests[2].Body.Should().Contain("proration_behavior=create_prorations");
    }

    [Fact]
    public async Task CreatePortalSession_returns_portal_url_and_validates_return_url()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)>();
        var gateway = CreateGateway(requests, (method, path, _) =>
        {
            if (method == HttpMethod.Post && path == "/v1/billing_portal/sessions")
                return JsonResponse("""{"id":"bps_1","url":"https://billing.stripe.test/p/session/bps_1","livemode":false}""");
            throw new InvalidOperationException($"Unexpected {method} {path}");
        });

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetSubProductAsync(SubProductId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeSubProduct(allowedOrigins: """["https://app.example.test"]"""));
        var resolver = CreateResolver(CommerceCredentialPurpose.NewWork);
        var service = new CommerceSubscriptionService(store.Object, resolver.Object, new CommerceStripeClient(gateway));

        var ok = await service.CreatePortalSessionAsync(SubProductId, new CreateCommercePortalSessionRequest(
            Environment: "test",
            StripeCustomerId: "cus_123",
            ReturnUrl: "https://app.example.test/account"));
        ok.IsError.Should().BeFalse();
        ok.Result!.PortalUrl.Should().Be("https://billing.stripe.test/p/session/bps_1");

        var bad = await service.CreatePortalSessionAsync(SubProductId, new CreateCommercePortalSessionRequest(
            Environment: "test",
            StripeCustomerId: "cus_123",
            ReturnUrl: "https://untrusted.example.test/account"));
        bad.IsError.Should().BeTrue();
        bad.Code.Should().Be(AzoaErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task Controller_enforces_sub_product_authorization_and_frozen_guard()
    {
        var ownerTenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();

        var store = new Mock<ICommerceMoneyStore>();
        store.Setup(s => s.GetSubProductAsync(SubProductId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeSubProduct(identityTenantId: ownerTenantId.ToString(), state: "active"));
        store.Setup(s => s.GetSubProductAsync("frozen-club", It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakeSubProduct(subProductId: "frozen-club", identityTenantId: ownerTenantId.ToString(), state: "frozen"));

        var resolver = CreateResolver(CommerceCredentialPurpose.NewWork);
        var client = new Mock<ICommerceStripeClient>();
        client.Setup(c => c.CreateBillingPortalSessionAsync(It.IsAny<CommerceStripeContext>(), It.IsAny<CommerceBillingPortalSessionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCallResult<CommerceBillingPortalSessionResult>.FromOutcome(
                StripeCommerceOutcome<CommerceBillingPortalSessionResult>.Success(
                    new CommerceBillingPortalSessionResult("bps_1", "https://billing.stripe.test/bps_1", false), 200, PlatformAccountId)));

        var service = new CommerceSubscriptionService(store.Object, resolver.Object, client.Object);
        var controller = new CommerceSubscriptionsController(store.Object, service);

        // Foreign tenant gets 404 (I14)
        controller.ControllerContext = MakeControllerContext(otherTenantId, isApiKey: true, hasProvisionScope: true);
        var denied = await controller.CreatePortalSession(
            SubProductId,
            new CreateCommercePortalSessionRequest("test", "cus_1", "https://app.example.test/back"),
            CancellationToken.None);
        denied.Result.Should().BeOfType<NotFoundObjectResult>();

        // Frozen sub-product gets 503
        controller.ControllerContext = MakeControllerContext(ownerTenantId, isApiKey: true, hasProvisionScope: true);
        var frozen = await controller.CreatePortalSession(
            "frozen-club",
            new CreateCommercePortalSessionRequest("test", "cus_1", "https://app.example.test/back"),
            CancellationToken.None);
        frozen.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

        // Authorized tenant succeeds
        var ok = await controller.CreatePortalSession(
            SubProductId,
            new CreateCommercePortalSessionRequest("test", "cus_1", "https://app.example.test/back"),
            CancellationToken.None);
        ok.Result.Should().BeOfType<OkObjectResult>();
    }

    private static ControllerContext MakeControllerContext(Guid tenantId, bool isApiKey, bool hasProvisionScope)
    {
        var claims = new List<Claim>
        {
            new("UserId", tenantId.ToString()),
            new("TenantId", tenantId.ToString()),
        };
        if (isApiKey)
            claims.Add(new("AuthMethod", "ApiKey"));
        if (hasProvisionScope)
            claims.Add(new("scope", ProvisioningScopeGate.Scope));

        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")),
            },
        };
    }

    private static SubProductState MakeSubProduct(
        string subProductId = SubProductId,
        string? identityTenantId = null,
        string state = "active",
        string? allowedOrigins = null)
    {
        var capsJson = allowedOrigins is null
            ? "{}"
            : $$"""{"allowedReturnOrigins":{{allowedOrigins}}}""";
        return new SubProductState
        {
            Id = subProductId,
            SubProductId = subProductId,
            IdentityTenantId = identityTenantId,
            State = state,
            Circuit = "closed",
            Capabilities = JsonDocument.Parse(capsJson).RootElement.Clone(),
        };
    }

    private static Mock<ICommerceCredentialResolver> CreateResolver(CommerceCredentialPurpose purpose)
    {
        var resolver = new Mock<ICommerceCredentialResolver>();
        var ctx = CreateContext(purpose);
        resolver.Setup(r => r.ResolveForNewWorkAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCredentialResolution.Of(ctx));
        return resolver;
    }

    private static CommerceStripeContext CreateContext(CommerceCredentialPurpose purpose)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = "https://api.stripe.test",
            ["Commerce:Stripe:test:RestrictedKey"] = "rk_test_1234567890",
            ["Commerce:Stripe:test:BrokerAccountId"] = PlatformAccountId,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<CommerceStripeNodeOptions>().Bind(configuration.GetSection(CommerceStripeNodeOptions.SectionName));
        services.AddSingleton(new CommerceStripeTestOverrides { AllowNonStripeApiBaseUrl = true });
        services.AddSingleton<CommerceStripeConfiguration>();
        var config = services.BuildServiceProvider().GetRequiredService<CommerceStripeConfiguration>();
        var creds = new StripeCredentials("https://api.stripe.test", "rk_test_1234567890", TimeSpan.FromSeconds(5));
        var breaker = new CommerceNodeKeyBreaker(config, new Mock<ICommerceStripeAccountProbe>().Object, TimeProvider.System, NullLogger<CommerceNodeKeyBreaker>.Instance);
        return new CommerceStripeContext(
            BindingId, CommerceModes.Broker, PlatformAccountId, "test", creds,
            purpose, null, null, breaker, new CommerceAccountCheckCache(config, TimeProvider.System));
    }

    private static StripeCommerceGateway CreateGateway(
        List<(HttpMethod Method, string Path, string Body, string? IdempotencyKey)> log,
        Func<HttpMethod, string, string, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(async req =>
        {
            var body = req.Content is null ? string.Empty : await req.Content.ReadAsStringAsync();
            var idem = req.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.FirstOrDefault() : null;
            log.Add((req.Method, req.RequestUri!.PathAndQuery, body, idem));
            return responder(req.Method, req.RequestUri.PathAndQuery, body);
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));
        return new StripeCommerceGateway(factory.Object, NullLogger<StripeCommerceGateway>.Instance);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK)
    {
        var msg = new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        msg.Headers.TryAddWithoutValidation("Stripe-Account", PlatformAccountId);
        return msg;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }
}
