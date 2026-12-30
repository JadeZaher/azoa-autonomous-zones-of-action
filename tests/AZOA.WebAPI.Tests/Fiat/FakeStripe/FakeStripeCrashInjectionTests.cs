using AZOA.WebAPI.Providers.Stripe;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Fiat.FakeStripe;

public sealed class FakeStripeCrashInjectionTests
{
    [Fact]
    public async Task DroppedResponseLeavesTheTransferAppliedAndTheSameKeyRecoversIt()
    {
        var stripe = new FakeStripeHandler();
        var gateway = new StripeConnectGateway(stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);
        var request = FakeStripeSamples.Transfer("transfer-key");
        stripe.InjectFault(HttpMethod.Post, "/v1/transfers", FakeStripeFault.DropResponseAfterApply);

        var lost = await gateway.CreatePayoutTransferAsync(stripe.Credentials, request);
        var group = await gateway.ListTransfersByGroupAsync(stripe.Credentials, "azoa-payout-" + request.PayoutId);
        var retried = await gateway.CreatePayoutTransferAsync(stripe.Credentials, request);

        lost.Code.Should().Be(FiatPayoutErrors.PayoutBusyCode);
        group.Result!.Transfers.Should().ContainSingle().Which.IntentId.Should().Be(request.PayoutId);
        retried.Result!.TransferId.Should().Be(group.Result.Transfers[0].TransferId).And.StartWith("tr_");
        stripe.TransferCount.Should().Be(1);
        stripe.CallsTo(HttpMethod.Post, "/v1/transfers").Select(call => (call.Outcome, call.ResponseDelivered))
            .Should().Equal((FakeStripeOutcome.Applied, false), (FakeStripeOutcome.Replayed, true));
    }

    [Fact]
    public async Task FailureBeforeApplyLeavesNothingBehindAndTheRetryAppliesOnce()
    {
        var stripe = new FakeStripeHandler();
        var gateway = new StripeConnectGateway(stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);
        var request = FakeStripeSamples.Transfer("transfer-key");
        stripe.InjectFault(HttpMethod.Post, "/v1/transfers", FakeStripeFault.FailBeforeApply);

        var lost = await gateway.CreatePayoutTransferAsync(stripe.Credentials, request);
        var countAfterFailure = stripe.TransferCount;
        var retried = await gateway.CreatePayoutTransferAsync(stripe.Credentials, request);

        lost.Code.Should().Be(FiatPayoutErrors.PayoutBusyCode);
        countAfterFailure.Should().Be(0);
        retried.IsError.Should().BeFalse();
        stripe.TransferCount.Should().Be(1);
        stripe.CallsTo(HttpMethod.Post, "/v1/transfers").Select(call => call.Outcome)
            .Should().Equal(FakeStripeOutcome.NotApplied, FakeStripeOutcome.Applied);
    }

    [Fact]
    public async Task TimeoutAfterApplyMakesCheckoutCreateRailBusyAndTheReplayReturnsTheSameSession()
    {
        var stripe = new FakeStripeHandler();
        var gateway = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);
        var request = FakeStripeSamples.Checkout("checkout-key");
        stripe.InjectFault(HttpMethod.Post, "/v1/checkout/sessions", FakeStripeFault.TimeoutAfterApply);

        var lost = await gateway.CreateCheckoutSessionAsync(stripe.Credentials, request);
        var countAfterTimeout = stripe.CheckoutSessionCount;
        var replayed = await gateway.CreateCheckoutSessionAsync(stripe.Credentials, request);

        lost.Code.Should().Be(FiatConsumerErrors.RailBusyCode);
        countAfterTimeout.Should().Be(1);
        replayed.Result!.SessionId.Should().StartWith("cs_");
        stripe.CheckoutSessionCount.Should().Be(1);
        (await gateway.GetCheckoutSessionAsync(stripe.Credentials, replayed.Result.SessionId)).Result!.AmountTotalMinorUnits.Should().Be(2500);
    }

    [Fact]
    public async Task InjectedServerErrorAppliesNothingAndOnlyTargetsTheMatchingPath()
    {
        var stripe = new FakeStripeHandler();
        var gateway = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);
        stripe.InjectFault(HttpMethod.Post, "/v1/checkout/sessions", FakeStripeFault.ServerErrorBeforeApply);

        var refunds = await gateway.ListRefundsForPaymentAsync(stripe.Credentials, "pi_none");
        var busy = await gateway.CreateCheckoutSessionAsync(stripe.Credentials, FakeStripeSamples.Checkout("checkout-key"));
        var recovered = await gateway.CreateCheckoutSessionAsync(stripe.Credentials, FakeStripeSamples.Checkout("checkout-key"));

        refunds.IsError.Should().BeFalse();
        busy.Code.Should().Be(FiatConsumerErrors.RailBusyCode);
        recovered.IsError.Should().BeFalse();
        stripe.CheckoutSessionCount.Should().Be(1);
    }
}
