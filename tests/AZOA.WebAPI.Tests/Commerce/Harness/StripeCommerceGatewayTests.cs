using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Commerce.Harness;

public sealed class StripeCommerceGatewayTests
{
    [Fact]
    public async Task ReversalAgainstAnEmptyConnectedBalanceIsARefusedDefiniteOutcomeAndReversesNothing()
    {
        var harness = new CommerceStripeHarness();
        harness.Stripe.EnforceConnectedBalance = true;
        var accountId = await harness.OnboardedAccountAsync();
        var transfer = (await harness.Gateway.CreateTransferAsync(harness.Credentials, CommerceStripeHarness.Transfer(accountId, "t1"))).Value!;
        harness.Stripe.SetConnectedBalance(accountId, "usd", 0); // the payee already paid out
        var reversal = new CommerceReversalRequest(transfer.TransferId, 5000, "intent-t1", "rev-1");

        var refused = await harness.Gateway.ReverseTransferAsync(harness.Credentials, reversal);

        refused.Kind.Should().Be(StripeOutcomeKind.Refused);
        refused.Refusal.Should().Be(StripeRefusalReason.ConnectedBalanceInsufficient);
        refused.IsDefinite.Should().BeTrue();
        harness.Stripe.TransferReversalCount.Should().Be(0);
        harness.Stripe.AvailableBalance("usd").Should().Be(100_000 - 5000);

        // A refusal never burns the key: once the payee holds funds again the same key reverses once.
        harness.Stripe.SetConnectedBalance(accountId, "usd", 5000);
        var retried = await harness.Gateway.ReverseTransferAsync(harness.Credentials, reversal);
        retried.Succeeded.Should().BeTrue();
        harness.Stripe.TransferReversalCount.Should().Be(1);
        harness.Stripe.AvailableBalance("usd").Should().Be(100_000);
    }

    [Fact]
    public async Task TimeoutOnTransferCreateIsAmbiguousAndRetryWithTheSameKeyYieldsOneTransfer()
    {
        var harness = new CommerceStripeHarness();
        var accountId = await harness.OnboardedAccountAsync();
        harness.Stripe.InjectFault(HttpMethod.Post, "/v1/transfers", FakeStripeFault.TimeoutAfterApply);
        var request = CommerceStripeHarness.Transfer(accountId, "t2");

        var first = await harness.Gateway.CreateTransferAsync(harness.Credentials, request);
        var retry = await harness.Gateway.CreateTransferAsync(harness.Credentials, request);

        first.Kind.Should().Be(StripeOutcomeKind.Ambiguous);
        first.IsDefinite.Should().BeFalse();
        first.Ambiguity.Should().Be(StripeAmbiguity.Timeout);
        retry.Succeeded.Should().BeTrue();
        harness.Stripe.TransferCount.Should().Be(1);
        harness.Stripe.AvailableBalance("usd").Should().Be(100_000 - 5000);

        var sends = harness.Stripe.CallsTo(HttpMethod.Post, "/v1/transfers").ToList();
        sends.Select(call => call.Outcome).Should().Equal(FakeStripeOutcome.Applied, FakeStripeOutcome.Replayed);
        sends[1].Form.Should().Equal(sends[0].Form, "a replay sends identical bytes under the same key");

        var found = await harness.Gateway.ListTransfersByGroupAsync(harness.Credentials, request.TransferGroup);
        found.Value!.Transfers.Should().ContainSingle().Which.TransferId.Should().Be(retry.Value!.TransferId);
    }

    public static TheoryData<string> AmbiguousFaults => new() { "server-error", "connection-drop", "timeout-before", "key-in-flight" };

    [Theory]
    [MemberData(nameof(AmbiguousFaults))]
    public async Task EveryUnknownOutcomeIsAmbiguousNeverRefused(string fault)
    {
        var harness = new CommerceStripeHarness();
        var accountId = await harness.OnboardedAccountAsync();
        var request = CommerceStripeHarness.Transfer(accountId, "t3");
        switch (fault)
        {
            case "server-error": harness.Stripe.InjectFault(HttpMethod.Post, "/v1/transfers", FakeStripeFault.ServerErrorBeforeApply); break;
            case "connection-drop": harness.Stripe.InjectFault(HttpMethod.Post, "/v1/transfers", FakeStripeFault.FailBeforeApply); break;
            case "timeout-before": harness.Stripe.InjectFault(HttpMethod.Post, "/v1/transfers", FakeStripeFault.TimeoutBeforeApply); break;
            default: harness.Stripe.HoldIdempotencyKeyInFlight(request.IdempotencyKey); break;
        }

        var outcome = await harness.Gateway.CreateTransferAsync(harness.Credentials, request);

        outcome.Kind.Should().Be(StripeOutcomeKind.Ambiguous);
        outcome.Refusal.Should().Be(StripeRefusalReason.None);
        harness.Stripe.TransferCount.Should().Be(0);
    }

    [Fact]
    public async Task TransferBeyondThePlatformBalanceIsADefiniteRefusalDistinctFromAConnectedShortfall()
    {
        var harness = new CommerceStripeHarness(platformUsd: 1000);
        harness.Stripe.EnforceBalance = true;
        var accountId = await harness.OnboardedAccountAsync();

        var outcome = await harness.Gateway.CreateTransferAsync(harness.Credentials, CommerceStripeHarness.Transfer(accountId, "t4", 5000));

        outcome.Kind.Should().Be(StripeOutcomeKind.Refused);
        outcome.Refusal.Should().Be(StripeRefusalReason.PlatformBalanceInsufficient);
        harness.Stripe.TransferCount.Should().Be(0);
    }

    [Fact]
    public async Task ManagedRiskAccountCreateIsBrandStampedAndAReplayOpensOneAccount()
    {
        var harness = new CommerceStripeHarness();
        var request = new CommerceAccountRequest("claim-a", "subject-a", "us", "acct-key-a");

        var first = await harness.Gateway.CreateConnectedAccountAsync(harness.Credentials, request);
        var second = await harness.Gateway.CreateConnectedAccountAsync(harness.Credentials, request);

        first.Succeeded.Should().BeTrue();
        second.Value!.AccountId.Should().Be(first.Value!.AccountId);
        harness.Stripe.AccountCount.Should().Be(1);
        first.Value.ControllerType.Should().Be("application");
        var form = harness.Stripe.CallsTo(HttpMethod.Post, "/v1/accounts").First().Form;
        form.Should().Contain(new KeyValuePair<string, string>("controller[losses][payments]", "stripe"))
            .And.Contain(new KeyValuePair<string, string>("capabilities[card_payments][requested]", "true"))
            .And.Contain(new KeyValuePair<string, string>("capabilities[transfers][requested]", "true"))
            .And.Contain(new KeyValuePair<string, string>("metadata[eb_brand]", StripeBrandStamp.OwnBrand))
            .And.Contain(new KeyValuePair<string, string>("metadata[eb_kind]", StripeBrandStamp.Kinds.ConnectedAccount));
        form.Select(pair => pair.Key).Should().NotContain("type");
    }

    [Fact]
    public async Task SharedAccountHoldsBothRailsAndAForeignBrandInOneBalance()
    {
        var harness = new CommerceStripeHarness(platformUsd: 100_000);
        var unitRail = new StripeConnectGateway(harness.Stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);
        var accountId = await harness.OnboardedAccountAsync();

        var commerce = await harness.Gateway.CreateTransferAsync(harness.Credentials, CommerceStripeHarness.Transfer(accountId, "c1", 3000));
        var unit = await unitRail.CreatePayoutTransferAsync(harness.Credentials, FakeStripeSamples.Transfer("u1", 2000));
        var foreign = harness.Stripe.AddForeignTransfer("acct_other", 1000, "usd", "glitxz");

        harness.Stripe.AvailableBalance("usd").Should().Be(100_000 - 3000 - 2000 - 1000);
        harness.Stripe.TransferCount.Should().Be(3);
        using var client = harness.Stripe.CreateClient();
        var (_, mine) = await client.GetJsonAsync("/v1/transfers/" + commerce.Value!.TransferId);
        var (_, theirs) = await client.GetJsonAsync("/v1/transfers/" + foreign);
        mine.GetProperty("metadata").GetProperty("eb_brand").GetString().Should().Be(StripeBrandStamp.OwnBrand);
        theirs.GetProperty("metadata").GetProperty("eb_brand").GetString().Should().Be("glitxz");
        unit.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task CheckoutSessionCreateRoundTripsWithGoodsRailTransferGroupAndDescriptorSuffix()
    {
        var harness = new CommerceStripeHarness();
        var request = new CommerceCheckoutSessionRequest(
            SubProductId: "aevani",
            OrderId: "ord-1",
            ClaimId: "clm-1",
            Currency: "USD",
            LineItems: [new CommerceCheckoutLineItem("Widget", 2500, 2, "USD")],
            SuccessUrl: "https://example.test/ok",
            CancelUrl: "https://example.test/cancel",
            ClientReferenceId: "ord-1",
            TransferGroup: "grp-ord-1",
            StatementDescriptorSuffix: "AEVANI-TOOLONG",
            CustomerEmail: "buyer@example.test",
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(60),
            IdempotencyKey: "cs-key-1",
            Metadata: new Dictionary<string, string>
            {
                ["azoa_rail"] = "hijack",
                ["custom_tag"] = "vip",
            });

        var created = await harness.Gateway.CreateCheckoutSessionAsync(harness.Credentials, request);
        created.Succeeded.Should().BeTrue();
        created.HttpStatusCode.Should().Be(200);
        created.Value!.Id.Should().StartWith("cs_");
        created.Value.AmountTotalMinor.Should().Be(5000);
        created.Value.Currency.Should().Be("usd");
        created.Value.CustomerEmail.Should().Be("buyer@example.test");
        created.Value.Metadata.Should().ContainKey("azoa_rail").WhoseValue.Should().Be("goods");
        created.Value.Metadata.Should().ContainKey("azoa_tenant").WhoseValue.Should().Be("aevani");
        created.Value.Metadata.Should().ContainKey("azoa_order_id").WhoseValue.Should().Be("ord-1");
        created.Value.Metadata.Should().ContainKey("custom_tag").WhoseValue.Should().Be("vip");

        var form = harness.Stripe.CallsTo(HttpMethod.Post, "/v1/checkout/sessions").Single().Form;
        form.Should().Contain(new KeyValuePair<string, string>("mode", "payment"))
            .And.Contain(new KeyValuePair<string, string>("payment_method_types[0]", "card"))
            .And.Contain(new KeyValuePair<string, string>("payment_intent_data[transfer_group]", "grp-ord-1"))
            .And.Contain(new KeyValuePair<string, string>("payment_intent_data[statement_descriptor_suffix]", "AEVANI-TOO"))
            .And.Contain(new KeyValuePair<string, string>("payment_intent_data[metadata][azoa_rail]", "goods"))
            .And.NotContain(new KeyValuePair<string, string>("metadata[azoa_rail]", "hijack"));

        var read = await harness.Gateway.GetCheckoutSessionAsync(harness.Credentials, created.Value.Id);
        read.Succeeded.Should().BeTrue();
        read.Value!.Id.Should().Be(created.Value.Id);

        harness.Stripe.CompleteCheckoutSession(created.Value.Id);
        var completed = await harness.Gateway.GetCheckoutSessionAsync(harness.Credentials, created.Value.Id);
        completed.Value!.PaymentIntentId.Should().StartWith("pi_");

        var pi = await harness.Gateway.GetPaymentIntentAsync(harness.Credentials, completed.Value.PaymentIntentId!);
        pi.Succeeded.Should().BeTrue();
        pi.Value!.AmountReceivedMinor.Should().Be(5000);
        pi.Value.TransferGroup.Should().Be("grp-ord-1");
        pi.Value.LatestChargeId.Should().StartWith("ch_");
        pi.Value.Metadata.Should().ContainKey("azoa_rail").WhoseValue.Should().Be("goods");
    }

    [Fact]
    public async Task RefundCreateListBalancePlatformAndConnectedDiagnosticsAllWork()
    {
        var harness = new CommerceStripeHarness(platformUsd: 40_000);
        var session = (await harness.Gateway.CreateCheckoutSessionAsync(harness.Credentials,
            new CommerceCheckoutSessionRequest(
                SubProductId: "aevani",
                OrderId: "ord-2",
                ClaimId: "clm-2",
                Currency: "usd",
                LineItems: [new CommerceCheckoutLineItem("Item", 1000, 1, "usd")],
                SuccessUrl: "https://example.test/ok",
                CancelUrl: "https://example.test/cancel",
                ClientReferenceId: "ord-2",
                TransferGroup: "grp-ord-2",
                StatementDescriptorSuffix: "AEVANI",
                CustomerEmail: null,
                ExpiresAt: null,
                IdempotencyKey: "cs-key-2"))).Value!;
        harness.Stripe.CompleteCheckoutSession(session.Id);
        var piId = (await harness.Gateway.GetCheckoutSessionAsync(harness.Credentials, session.Id)).Value!.PaymentIntentId!;

        var refund = await harness.Gateway.CreateRefundAsync(harness.Credentials,
            new CommerceRefundRequest(piId, 400, "ord-2", "ref-1", "ref-key-1",
                new Dictionary<string, string> { ["azoa_rail"] = "override", ["reason_code"] = "damaged" }));
        refund.Succeeded.Should().BeTrue();
        refund.HttpStatusCode.Should().Be(200);
        refund.Value!.AmountMinor.Should().Be(400);
        refund.Value.Livemode.Should().BeNull();
        refund.Value.Metadata.Should().ContainKey("azoa_rail").WhoseValue.Should().Be("goods");
        refund.Value.Metadata.Should().ContainKey("reason_code").WhoseValue.Should().Be("damaged");

        var list = await harness.Gateway.ListRefundsByPaymentIntentAsync(harness.Credentials, piId);
        list.Succeeded.Should().BeTrue();
        list.Value!.HasMore.Should().BeFalse();
        list.Value.Refunds.Should().ContainSingle().Which.Id.Should().Be(refund.Value.Id);

        var balance = await harness.Gateway.GetBalanceAsync(harness.Credentials);
        balance.Succeeded.Should().BeTrue();
        balance.Value!.Livemode.Should().BeFalse();
        balance.Value.Available.Should().Contain(entry => entry.Currency == "usd" && entry.AmountMinor == 40_600);

        var platform = await harness.Gateway.GetPlatformAccountAsync(harness.Credentials);
        platform.Succeeded.Should().BeTrue();
        platform.HttpStatusCode.Should().Be(200);
        platform.ResponseAccountId.Should().Be(harness.Stripe.PlatformAccountId);
        platform.Value!.Country.Should().Be("US");
        platform.Value.ChargesEnabled.Should().BeTrue();
        platform.Value.PayoutsEnabled.Should().BeTrue();
        platform.Value.TransfersActive.Should().BeTrue();
        platform.Value.Livemode.Should().BeNull();
        platform.Value.CurrentlyDue.Should().BeEmpty();
        platform.Value.DisabledReason.Should().BeNull();

        var connectedId = (await harness.Gateway.CreateConnectedAccountAsync(harness.Credentials,
            new CommerceAccountRequest("claim-d", "subject-d", "US", "acct-d"))).Value!.AccountId;
        var diagBefore = await harness.Gateway.GetConnectedAccountDiagnosticsAsync(harness.Credentials, connectedId);
        diagBefore.Succeeded.Should().BeTrue();
        diagBefore.ResponseAccountId.Should().Be(connectedId);
        diagBefore.Value!.Country.Should().Be("US");
        diagBefore.Value.ControllerType.Should().Be("application");
        diagBefore.Value.TransfersActive.Should().BeFalse();
        diagBefore.Value.Livemode.Should().BeNull();
        diagBefore.Value.CurrentlyDue.Should().NotBeEmpty();
        diagBefore.Value.DisabledReason.Should().Be("requirements.past_due");

        harness.Stripe.CompleteAccountOnboarding(connectedId);
        var diagAfter = await harness.Gateway.GetConnectedAccountDiagnosticsAsync(harness.Credentials, connectedId);
        diagAfter.Value!.TransfersActive.Should().BeTrue();
        diagAfter.Value.PayoutsEnabled.Should().BeTrue();
        diagAfter.Value.ReadyForFunding.Should().BeTrue();
        diagAfter.Value.CurrentlyDue.Should().BeEmpty();
        diagAfter.Value.DisabledReason.Should().BeNull();
    }
}
