using System.Net;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Stripe;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Fiat.FakeStripe;

public sealed class FakeStripeIdempotencyTests
{
    private static StripeGateway Gateway(FakeStripeHandler stripe) => new(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);

    private static StripeConnectGateway ConnectGateway(FakeStripeHandler stripe) => new(stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);

    [Fact]
    public async Task ReplayedRefundReturnsTheStoredRefundAndMovesMoneyOnce()
    {
        var stripe = new FakeStripeHandler();
        using var client = stripe.CreateClient();
        var paymentIntentId = await FakeStripeSamples.SettledPaymentIntentAsync(client, 1000);
        var gateway = Gateway(stripe);

        var first = await gateway.CreateRefundAsync(stripe.Credentials, paymentIntentId, 400, "intent-1", "refund-key");
        var second = await gateway.CreateRefundAsync(stripe.Credentials, paymentIntentId, 400, "intent-1", "refund-key");

        first.IsError.Should().BeFalse();
        second.Result!.Id.Should().Be(first.Result!.Id).And.StartWith("re_");
        stripe.RefundCount.Should().Be(1);
        stripe.AvailableBalance("usd").Should().Be(600);
        stripe.CallsTo(HttpMethod.Post, "/v1/refunds").Select(call => call.Outcome)
            .Should().Equal(FakeStripeOutcome.Applied, FakeStripeOutcome.Replayed);
    }

    [Fact]
    public async Task SameKeyWithDifferentParametersIsAnIdempotencyErrorAndChangesNothing()
    {
        var stripe = new FakeStripeHandler();
        using var client = stripe.CreateClient();
        var paymentIntentId = await FakeStripeSamples.SettledPaymentIntentAsync(client, 1000);
        var gateway = Gateway(stripe);
        await gateway.CreateRefundAsync(stripe.Credentials, paymentIntentId, 400, "intent-1", "refund-key");

        var mismatched = await gateway.CreateRefundAsync(stripe.Credentials, paymentIntentId, 300, "intent-1", "refund-key");
        var (status, body) = await client.PostFormAsync("/v1/refunds", "refund-key",
            ("payment_intent", paymentIntentId), ("amount", "300"));

        mismatched.IsError.Should().BeTrue();
        status.Should().Be(HttpStatusCode.BadRequest);
        body.GetProperty("error").GetProperty("type").GetString().Should().Be("idempotency_error");
        stripe.RefundCount.Should().Be(1);
        stripe.AvailableBalance("usd").Should().Be(600);
        stripe.CallsTo(HttpMethod.Post, "/v1/refunds").Last().Outcome.Should().Be(FakeStripeOutcome.IdempotencyMismatch);
    }

    [Fact]
    public async Task ConnectGatewayTreatsAnIdempotencyErrorAsUnknownOutcomeNotARefusal()
    {
        var stripe = new FakeStripeHandler();
        var gateway = ConnectGateway(stripe);
        var transfer = (await gateway.CreatePayoutTransferAsync(stripe.Credentials, FakeStripeSamples.Transfer("transfer-key"))).Result!;
        await gateway.ReverseTransferAsync(stripe.Credentials, transfer.TransferId, 1000, "payout-1", "reverse-key");

        var mismatched = await gateway.ReverseTransferAsync(stripe.Credentials, transfer.TransferId, 500, "payout-1", "reverse-key");

        mismatched.IsError.Should().BeTrue();
        mismatched.Code.Should().Be(FiatPayoutErrors.PayoutBusyCode);
        stripe.TransferReversalCount.Should().Be(1);
    }

    [Fact]
    public async Task KeyHeldByAnInFlightRequestAnswersConflictUntilReleased()
    {
        var stripe = new FakeStripeHandler();
        var gateway = Gateway(stripe);
        stripe.HoldIdempotencyKeyInFlight("checkout-key");

        var blocked = await gateway.CreateCheckoutSessionAsync(stripe.Credentials, FakeStripeSamples.Checkout("checkout-key"));
        stripe.ReleaseIdempotencyKey("checkout-key");
        var retried = await gateway.CreateCheckoutSessionAsync(stripe.Credentials, FakeStripeSamples.Checkout("checkout-key"));

        blocked.Code.Should().Be(AzoaErrorCodes.Conflict);
        retried.IsError.Should().BeFalse();
        stripe.CheckoutSessionCount.Should().Be(1);
    }

    [Fact]
    public async Task ARefusedRequestDoesNotReserveItsKey()
    {
        var stripe = new FakeStripeHandler();
        using var client = stripe.CreateClient();
        var paymentIntentId = await FakeStripeSamples.SettledPaymentIntentAsync(client, 1000);

        var tooLarge = await client.PostFormAsync("/v1/refunds", "refund-key", ("payment_intent", paymentIntentId), ("amount", "5000"));
        var corrected = await client.PostFormAsync("/v1/refunds", "refund-key", ("payment_intent", paymentIntentId), ("amount", "1000"));

        tooLarge.Status.Should().Be(HttpStatusCode.BadRequest);
        corrected.Status.Should().Be(HttpStatusCode.OK);
        stripe.RefundCount.Should().Be(1);
    }
}
