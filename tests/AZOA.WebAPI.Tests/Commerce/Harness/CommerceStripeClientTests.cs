// SPDX-License-Identifier: UNLICENSED

using System.Net;
using System.Text;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AZOA.WebAPI.Tests.Commerce.Harness;

public sealed class CommerceStripeClientTests
{
    private const string PlatformAccount = "acct_escherbridge_test";
    private const string BrokerKey = "rk_test_wrapper_0001";

    [Fact]
    public async Task UnpermittedOperationIsRefusedBeforeAnyHttpCall()
    {
        var harness = CreateFixture();
        // NewWork permits checkout/account creation, NOT RetrieveBalance or CreateRefund.
        var context = harness.CreateContext(CommerceCredentialPurpose.NewWork, environment: "test");

        var balance = await harness.Client.GetBalanceAsync(context);
        var refund = await harness.Client.CreateRefundAsync(context,
            new CommerceRefundRequest("pi_1", 100, "ord-1", "ref-1", "k-1"));

        balance.Succeeded.Should().BeFalse();
        balance.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.KeyLacksPermission);
        refund.Succeeded.Should().BeFalse();
        refund.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.KeyLacksPermission);
        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task TailContextWithEmptyParentRecordIdIsRefusedBeforeHttp()
    {
        var harness = CreateFixture();
        var context = harness.CreateContext(
            CommerceCredentialPurpose.Tail,
            environment: "test",
            tailKind: CommerceTailKind.Refund,
            parent: new CommerceParentRow("commerce_payment", ""));

        var result = await harness.Client.CreateRefundAsync(context,
            new CommerceRefundRequest("pi_1", 100, "ord-1", "ref-1", "k-1"));

        result.Succeeded.Should().BeFalse();
        result.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task LivemodeMismatchOn2xxRefusesWithKeyEnvironmentMismatch()
    {
        var harness = CreateFixture();
        // Context claims "live", but FakeStripeHandler always returns livemode=false.
        var context = harness.CreateContext(CommerceCredentialPurpose.Node, environment: "live");

        var result = await harness.Client.GetBalanceAsync(context);

        result.Succeeded.Should().BeFalse();
        result.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.KeyEnvironmentMismatch);
        result.Outcome!.Succeeded.Should().BeTrue();
        harness.Stripe.CallsTo(HttpMethod.Get, "/v1/balance").Should().ContainSingle();
    }

    [Fact]
    public async Task UnauthorizedResponseTriggersObserveResponseAndPlatformProbe()
    {
        var probe = new StubProbe(CommerceAccountProbeOutcome.Rejected);
        var handler = new FixedStatusHandler(HttpStatusCode.Unauthorized,
            """{"error":{"type":"authentication_error","code":"invalid_api_key","message":"bad key"}}""");
        var harness = CreateFixture(probe: probe, httpFactory: new SingleHandlerFactory(handler));
        var context = harness.CreateContext(CommerceCredentialPurpose.Node, environment: "test");

        var result = await harness.Client.GetBalanceAsync(context);

        result.Succeeded.Should().BeFalse();
        result.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.CredentialsRejected);
        probe.CallCount.Should().Be(1);
        harness.Breaker.IsOpen("test").Should().BeTrue();
    }

    [Fact]
    public async Task ConnectedAccountDiagnosticsSucceedsForBrokerWithoutFalseAccountMismatch()
    {
        var harness = CreateFixture();
        var newWork = harness.CreateContext(CommerceCredentialPurpose.NewWork, environment: "test");

        var created = await harness.Client.CreateConnectedAccountAsync(newWork,
            new CommerceAccountRequest("clm-1", "subj-1", "US", "acct-key-1"));
        created.Succeeded.Should().BeTrue();
        var connectedId = created.Outcome!.Value!.AccountId;
        connectedId.Should().NotBe(PlatformAccount);

        var diag = await harness.Client.GetConnectedAccountDiagnosticsAsync(newWork, connectedId);
        diag.Succeeded.Should().BeTrue();
        diag.Refusal.Should().BeNull();
        diag.Outcome!.Value!.Id.Should().Be(connectedId);
    }

    [Fact]
    public async Task PlatformAccountMismatchReturnsAccountMismatchRefusal()
    {
        var harness = CreateFixture();
        harness.Stripe.PlatformAccountId = "acct_unexpected_other";
        var context = harness.CreateContext(CommerceCredentialPurpose.Node, environment: "test");

        var result = await harness.Client.GetPlatformAccountAsync(context);

        result.Succeeded.Should().BeFalse();
        result.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.AccountMismatch);
    }

    [Fact]
    public async Task LiveModeAcceptsRefundAndAccountResponsesWhenLivemodeIsAbsent()
    {
        var harness = CreateFixture();
        var testNewWork = harness.CreateContext(CommerceCredentialPurpose.NewWork, environment: "test");
        var connected = await harness.Client.CreateConnectedAccountAsync(testNewWork,
            new CommerceAccountRequest("clm-live-1", "subj-live-1", "US", "acct-live-1"));
        connected.Succeeded.Should().BeTrue();
        var connectedId = connected.Outcome!.Value!.AccountId;

        var session = (await harness.Gateway.CreateCheckoutSessionAsync(testNewWork.GatewayCredentials(),
            new CommerceCheckoutSessionRequest(
                SubProductId: "aevani",
                OrderId: "ord-live-1",
                ClaimId: "clm-live-1",
                Currency: "usd",
                LineItems: [new CommerceCheckoutLineItem("Item", 1000, 1, "usd")],
                SuccessUrl: "https://example.test/ok",
                CancelUrl: "https://example.test/cancel",
                ClientReferenceId: "ord-live-1",
                TransferGroup: "grp-live-1",
                StatementDescriptorSuffix: "AEVANI",
                CustomerEmail: null,
                ExpiresAt: null,
                IdempotencyKey: "cs-live-1"))).Value!;
        harness.Stripe.CompleteCheckoutSession(session.Id);
        var piId = (await harness.Gateway.GetCheckoutSessionAsync(testNewWork.GatewayCredentials(), session.Id)).Value!.PaymentIntentId!;

        var liveNode = harness.CreateContext(CommerceCredentialPurpose.Node, environment: "live");
        var liveRefundTail = harness.CreateContext(
            CommerceCredentialPurpose.Tail,
            environment: "live",
            tailKind: CommerceTailKind.Refund,
            parent: new CommerceParentRow("commerce_payment", "pay_1", piId));

        var createdRefund = await harness.Client.CreateRefundAsync(liveRefundTail,
            new CommerceRefundRequest(piId, 250, "ord-live-1", "ref-live-1", "ref-key-live-1"));
        createdRefund.Succeeded.Should().BeTrue();
        createdRefund.Outcome!.Value!.Livemode.Should().BeNull();

        var listedRefunds = await harness.Client.ListRefundsByPaymentIntentAsync(liveRefundTail, piId);
        listedRefunds.Succeeded.Should().BeTrue();
        listedRefunds.Outcome!.Value!.Refunds.Should().ContainSingle().Which.Livemode.Should().BeNull();

        var platform = await harness.Client.GetPlatformAccountAsync(liveNode);
        platform.Succeeded.Should().BeTrue();
        platform.Outcome!.Value!.Livemode.Should().BeNull();

        var connectedDiag = await harness.Client.GetConnectedAccountDiagnosticsAsync(liveNode, connectedId);
        connectedDiag.Succeeded.Should().BeTrue();
        connectedDiag.Outcome!.Value!.Livemode.Should().BeNull();
    }

    [Fact]
    public async Task LiveModeRefusesRefundAndAccountResponsesWhenLivemodeIsExplicitlyFalse()
    {
        var refundHandler = new FixedStatusHandler(HttpStatusCode.OK,
            """{"id":"re_1","object":"refund","payment_intent":"pi_1","amount":100,"currency":"usd","status":"succeeded","livemode":false,"metadata":{}}""");
        var refundListHandler = new FixedStatusHandler(HttpStatusCode.OK,
            """{"object":"list","has_more":false,"data":[{"id":"re_1","object":"refund","payment_intent":"pi_1","amount":100,"currency":"usd","status":"succeeded","livemode":false,"metadata":{}}]}""");
        var platformHandler = new FixedStatusHandler(HttpStatusCode.OK,
            $$"""{"id":"{{PlatformAccount}}","object":"account","country":"US","charges_enabled":true,"payouts_enabled":true,"details_submitted":true,"capabilities":{"transfers":"active"},"requirements":{"currently_due":[]},"livemode":false}""");
        var connectedHandler = new FixedStatusHandler(HttpStatusCode.OK,
            """{"id":"acct_conn_1","object":"account","country":"US","charges_enabled":false,"payouts_enabled":true,"details_submitted":true,"capabilities":{"transfers":"active"},"requirements":{"currently_due":[]},"livemode":false}""");

        var liveNode = CreateFixture().CreateContext(CommerceCredentialPurpose.Node, environment: "live");
        var liveTail = CreateFixture().CreateContext(
            CommerceCredentialPurpose.Tail,
            environment: "live",
            tailKind: CommerceTailKind.Refund,
            parent: new CommerceParentRow("commerce_payment", "pay_1", "pi_1"));

        var refundResult = await CreateFixture(httpFactory: new SingleHandlerFactory(refundHandler)).Client
            .CreateRefundAsync(liveTail, new CommerceRefundRequest("pi_1", 100, "ord-1", "ref-1", "k-1"));
        refundResult.Succeeded.Should().BeFalse();
        refundResult.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.KeyEnvironmentMismatch);

        var refundListResult = await CreateFixture(httpFactory: new SingleHandlerFactory(refundListHandler)).Client
            .ListRefundsByPaymentIntentAsync(liveTail, "pi_1");
        refundListResult.Succeeded.Should().BeFalse();
        refundListResult.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.KeyEnvironmentMismatch);

        var platformResult = await CreateFixture(httpFactory: new SingleHandlerFactory(platformHandler)).Client
            .GetPlatformAccountAsync(liveNode);
        platformResult.Succeeded.Should().BeFalse();
        platformResult.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.KeyEnvironmentMismatch);

        var connectedResult = await CreateFixture(httpFactory: new SingleHandlerFactory(connectedHandler)).Client
            .GetConnectedAccountDiagnosticsAsync(liveNode, "acct_conn_1");
        connectedResult.Succeeded.Should().BeFalse();
        connectedResult.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.KeyEnvironmentMismatch);
    }

    [Fact]
    public async Task TailContextWithNullParentRefusesWithTailParentMissingBeforeHttp()
    {
        var harness = CreateFixture();
        var context = harness.CreateContext(
            CommerceCredentialPurpose.Tail,
            environment: "test",
            tailKind: CommerceTailKind.Refund,
            parent: null);

        var result = await harness.Client.CreateRefundAsync(context,
            new CommerceRefundRequest("pi_1", 100, "ord-1", "ref-1", "k-1"));

        result.Succeeded.Should().BeFalse();
        result.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMissing);
        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task TailContextRefusesMismatchedStripeObjectIdBeforeHttp()
    {
        var harness = CreateFixture();
        var refundTail = harness.CreateContext(
            CommerceCredentialPurpose.Tail,
            environment: "test",
            tailKind: CommerceTailKind.Refund,
            parent: new CommerceParentRow("commerce_payment", "pay_1", "pi_expected"));
        var reversalTail = harness.CreateContext(
            CommerceCredentialPurpose.Tail,
            environment: "test",
            tailKind: CommerceTailKind.TransferReversal,
            parent: new CommerceParentRow("payout_instruction", "ins_1", "tr_expected"));

        var createRefund = await harness.Client.CreateRefundAsync(refundTail,
            new CommerceRefundRequest("pi_other", 100, "ord-1", "ref-1", "k-1"));
        var listRefunds = await harness.Client.ListRefundsByPaymentIntentAsync(refundTail, "pi_other");
        var getPaymentIntent = await harness.Client.GetPaymentIntentAsync(refundTail, "pi_other");
        var reverseTransfer = await harness.Client.ReverseTransferAsync(reversalTail,
            new CommerceReversalRequest("tr_other", 100, "intent-1", "rev-1"));
        var getTransfer = await harness.Client.GetTransferAsync(reversalTail, "tr_other");

        createRefund.Succeeded.Should().BeFalse();
        createRefund.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        listRefunds.Succeeded.Should().BeFalse();
        listRefunds.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        getPaymentIntent.Succeeded.Should().BeFalse();
        getPaymentIntent.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        reverseTransfer.Succeeded.Should().BeFalse();
        reverseTransfer.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        getTransfer.Succeeded.Should().BeFalse();
        getTransfer.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TailContextWithMissingExpectedStripeIdRefusesBeforeHttp(string? expectedStripeId)
    {
        var harness = CreateFixture();
        var refundTail = harness.CreateContext(
            CommerceCredentialPurpose.Tail,
            environment: "test",
            tailKind: CommerceTailKind.Refund,
            parent: new CommerceParentRow("commerce_payment", "pay_1", expectedStripeId));
        var reversalTail = harness.CreateContext(
            CommerceCredentialPurpose.Tail,
            environment: "test",
            tailKind: CommerceTailKind.TransferReversal,
            parent: new CommerceParentRow("payout_instruction", "ins_1", expectedStripeId));

        var createRefund = await harness.Client.CreateRefundAsync(refundTail,
            new CommerceRefundRequest("pi_any", 100, "ord-1", "ref-1", "k-1"));
        var listRefunds = await harness.Client.ListRefundsByPaymentIntentAsync(refundTail, "pi_any");
        var getPaymentIntent = await harness.Client.GetPaymentIntentAsync(refundTail, "pi_any");
        var reverseTransfer = await harness.Client.ReverseTransferAsync(reversalTail,
            new CommerceReversalRequest("tr_any", 100, "intent-1", "rev-1"));
        var getTransfer = await harness.Client.GetTransferAsync(reversalTail, "tr_any");

        createRefund.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        listRefunds.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        getPaymentIntent.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        reverseTransfer.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        getTransfer.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);
        harness.Stripe.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveForTailRefusesCallerStripeIdOverrideAndPinsStoredStripeObjectId()
    {
        var binding = new AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce.CommerceCredentialBinding
        {
            Id = "commerce_credential_binding:bnd_tail",
            SubProductId = "sp_tail",
            Environment = "test",
            Mode = CommerceModes.Broker,
            StripeAccountId = PlatformAccount,
            State = "draining",
        };
        var bindings = new Mock<ICommerceBindingReader>();
        bindings.Setup(b => b.GetAsync("bnd_tail", It.IsAny<CancellationToken>())).ReturnsAsync(binding);
        bindings.Setup(b => b.GetParentAsync("commerce_payment", "pay_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommerceRowBinding("commerce_credential_binding:bnd_tail", "sp_tail", "test", "pi_stored"));

        var keySource = new Mock<ICommerceKeySource>();
        keySource.SetupGet(k => k.Mode).Returns(CommerceModes.Broker);
        keySource.Setup(k => k.MoneyKeyFor(binding)).Returns(CommerceKeyLookup.Of(BrokerKey));

        var brokerAccounts = new Mock<ICommerceBrokerAccountSource>();
        brokerAccounts.Setup(b => b.BrokerAccountId("test")).Returns(PlatformAccount);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = FakeStripeHandler.BaseUrl,
            ["Commerce:Stripe:test:RestrictedKey"] = BrokerKey,
            ["Commerce:Stripe:test:BrokerAccountId"] = PlatformAccount,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<CommerceStripeNodeOptions>().Bind(configuration.GetSection(CommerceStripeNodeOptions.SectionName));
        services.AddSingleton(new CommerceStripeTestOverrides { AllowNonStripeApiBaseUrl = true });
        services.AddSingleton<CommerceStripeConfiguration>();
        var config = services.BuildServiceProvider().GetRequiredService<CommerceStripeConfiguration>();
        var probe = new StubProbe(CommerceAccountProbeOutcome.Account, PlatformAccount);
        var resolver = new CommerceCredentialResolver(
            bindings.Object,
            [keySource.Object],
            brokerAccounts.Object,
            probe,
            new CommerceAccountCheckCache(config, TimeProvider.System),
            new CommerceNodeKeyBreaker(config, probe, TimeProvider.System, NullLogger<CommerceNodeKeyBreaker>.Instance),
            config);

        var row = new CommerceBindingRow("commerce_credential_binding:bnd_tail", "sp_tail", "test");
        var overridden = await resolver.ResolveForTailAsync(row, new CommerceParentRow("commerce_payment", "pay_1", "pi_spoofed"), CommerceTailKind.Refund);
        overridden.Resolved.Should().BeFalse();
        overridden.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.TailParentMismatch);

        var pinned = await resolver.ResolveForTailAsync(row, new CommerceParentRow("commerce_payment", "pay_1"), CommerceTailKind.Refund);
        pinned.Resolved.Should().BeTrue();
        pinned.Context!.Parent!.ExpectedStripeId.Should().Be("pi_stored");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AccountReadsRefuse2xxResponseWithMissingAccountId(string? responseAccountId)
    {
        var diagnostics = new CommercePlatformAccountDiagnostics(
            Id: "acct_ignored",
            Country: "US",
            ChargesEnabled: true,
            PayoutsEnabled: true,
            DetailsSubmitted: true,
            Capabilities: new Dictionary<string, string> { ["transfers"] = "active" },
            ControllerType: "application",
            DisabledReason: null,
            CurrentlyDue: [],
            Livemode: null);
        var account = new StripeConnectedAccount { AccountId = "acct_ignored", PayoutsEnabled = true, DetailsSubmitted = true, TransfersActive = true };
        var gateway = new Mock<IStripeCommerceGateway>();
        gateway.Setup(g => g.GetPlatformAccountAsync(It.IsAny<StripeCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(StripeCommerceOutcome<CommercePlatformAccountDiagnostics>.Success(diagnostics, 200, responseAccountId));
        gateway.Setup(g => g.GetConnectedAccountDiagnosticsAsync(It.IsAny<StripeCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(StripeCommerceOutcome<CommercePlatformAccountDiagnostics>.Success(diagnostics, 200, responseAccountId));
        gateway.Setup(g => g.CreateConnectedAccountAsync(It.IsAny<StripeCredentials>(), It.IsAny<CommerceAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(StripeCommerceOutcome<StripeConnectedAccount>.Success(account, 200, responseAccountId));
        gateway.Setup(g => g.GetConnectedAccountAsync(It.IsAny<StripeCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(StripeCommerceOutcome<StripeConnectedAccount>.Success(account, 200, responseAccountId));

        var client = new CommerceStripeClient(gateway.Object);
        var fixture = CreateFixture();
        var node = fixture.CreateContext(CommerceCredentialPurpose.Node, environment: "test");
        var newWork = fixture.CreateContext(CommerceCredentialPurpose.NewWork, environment: "test");

        var platform = await client.GetPlatformAccountAsync(node);
        var connected = await client.GetConnectedAccountDiagnosticsAsync(node, "acct_expected");
        var createdAccount = await client.CreateConnectedAccountAsync(newWork, new CommerceAccountRequest("clm-1", "subj-1", "US", "k-1"));
        var readAccount = await client.GetConnectedAccountAsync(node, "acct_expected");

        platform.Succeeded.Should().BeFalse();
        platform.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.AccountMismatch);
        connected.Succeeded.Should().BeFalse();
        connected.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.AccountMismatch);
        createdAccount.Succeeded.Should().BeFalse();
        createdAccount.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.AccountMismatch);
        readAccount.Succeeded.Should().BeFalse();
        readAccount.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.AccountMismatch);
    }

    [Fact]
    public void AddCommerceCredentialsRegistersGatewayAndWrapper()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCommerceCredentials(configuration, runHealthWorker: false);
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IStripeCommerceGateway>().Should().BeOfType<StripeCommerceGateway>();
        provider.GetRequiredService<ICommerceStripeClient>().Should().BeOfType<CommerceStripeClient>();
    }

    private static Fixture CreateFixture(ICommerceStripeAccountProbe? probe = null, IHttpClientFactory? httpFactory = null)
    {
        var stripe = new FakeStripeHandler { PlatformAccountId = PlatformAccount };
        stripe.SetBalance("usd", 25_000);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = FakeStripeHandler.BaseUrl,
            ["Commerce:Stripe:test:RestrictedKey"] = BrokerKey,
            ["Commerce:Stripe:test:BrokerAccountId"] = PlatformAccount,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<CommerceStripeNodeOptions>().Bind(configuration.GetSection(CommerceStripeNodeOptions.SectionName));
        services.AddSingleton(new CommerceStripeTestOverrides { AllowNonStripeApiBaseUrl = true });
        services.AddSingleton<CommerceStripeConfiguration>();
        var sp = services.BuildServiceProvider();
        var config = sp.GetRequiredService<CommerceStripeConfiguration>();
        var clock = TimeProvider.System;
        var activeProbe = probe ?? new StubProbe(CommerceAccountProbeOutcome.Account, PlatformAccount);
        var breaker = new CommerceNodeKeyBreaker(config, activeProbe, clock, NullLogger<CommerceNodeKeyBreaker>.Instance);
        var cache = new CommerceAccountCheckCache(config, clock);
        var factory = httpFactory ?? stripe.HttpClientFactory;
        var gateway = new StripeCommerceGateway(factory, NullLogger<StripeCommerceGateway>.Instance);
        var client = new CommerceStripeClient(gateway);
        return new Fixture(stripe, gateway, client, breaker, cache);
    }

    private sealed record Fixture(
        FakeStripeHandler Stripe,
        StripeCommerceGateway Gateway,
        CommerceStripeClient Client,
        CommerceNodeKeyBreaker Breaker,
        CommerceAccountCheckCache Cache)
    {
        public CommerceStripeContext CreateContext(
            CommerceCredentialPurpose purpose,
            string environment,
            CommerceTailKind? tailKind = null,
            CommerceParentRow? parent = null)
            => new(
                bindingId: "bnd_1",
                mode: CommerceModes.Broker,
                stripeAccountId: PlatformAccount,
                environment: environment,
                credentials: new StripeCredentials(FakeStripeHandler.BaseUrl, "sk_test_fake_stripe", TimeSpan.FromSeconds(5), StampBrand: true),
                purpose: purpose,
                tailKind: tailKind,
                parent: parent,
                breaker: Breaker,
                accountChecks: Cache);
    }

    private sealed class StubProbe(CommerceAccountProbeOutcome outcome, string? accountId = null) : ICommerceStripeAccountProbe
    {
        public int CallCount { get; private set; }

        public Task<CommerceAccountProbeResult> AccountOfAsync(StripeCredentials credentials, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(new CommerceAccountProbeResult(outcome, accountId));
        }
    }

    private sealed class FixedStatusHandler(HttpStatusCode status, string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
