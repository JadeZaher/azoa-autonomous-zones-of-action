using System.Net;
using AZOA.WebAPI.Providers.Stripe;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Fiat.FakeStripe;

public sealed class FakeStripeEndpointTests
{
    [Fact]
    public async Task ManualCapturePaymentIntentLifecycle()
    {
        var stripe = new FakeStripeHandler { FeeMinorUnits = 30 };
        using var client = stripe.CreateClient();

        var (_, created) = await client.PostFormAsync("/v1/payment_intents", null,
            ("amount", "1000"), ("currency", "USD"), ("capture_method", "manual"), ("confirm", "true"), ("metadata[azoa_intent_id]", "intent-1"));
        var id = created.GetProperty("id").GetString()!;
        var (_, captured) = await client.PostFormAsync($"/v1/payment_intents/{id}/capture", "capture-key", ("amount_to_capture", "600"));
        var (lateCancelStatus, lateCancel) = await client.PostFormAsync($"/v1/payment_intents/{id}/cancel", null);
        var (_, expanded) = await client.GetJsonAsync($"/v1/payment_intents/{id}?expand%5B%5D=latest_charge.balance_transaction");

        id.Should().StartWith("pi_");
        created.GetProperty("status").GetString().Should().Be("requires_capture");
        created.GetProperty("currency").GetString().Should().Be("usd");
        created.GetProperty("metadata").GetProperty("azoa_intent_id").GetString().Should().Be("intent-1");
        captured.GetProperty("status").GetString().Should().Be("succeeded");
        captured.GetProperty("amount_received").GetInt64().Should().Be(600);
        lateCancelStatus.Should().Be(HttpStatusCode.BadRequest);
        lateCancel.GetProperty("error").GetProperty("code").GetString().Should().Be("payment_intent_unexpected_state");
        var charge = expanded.GetProperty("latest_charge");
        charge.GetProperty("id").GetString().Should().StartWith("ch_");
        charge.GetProperty("balance_transaction").GetProperty("net").GetInt64().Should().Be(570);
        stripe.AvailableBalance("usd").Should().Be(570);
    }

    [Fact]
    public async Task UncapturedPaymentIntentCancelsAndEmitsAnEvent()
    {
        var stripe = new FakeStripeHandler();
        using var client = stripe.CreateClient();
        var (_, created) = await client.PostFormAsync("/v1/payment_intents", null, ("amount", "500"), ("currency", "usd"), ("capture_method", "manual"), ("confirm", "true"));
        var id = created.GetProperty("id").GetString()!;

        var (_, canceled) = await client.PostFormAsync($"/v1/payment_intents/{id}/cancel", null, ("cancellation_reason", "requested_by_customer"));
        var (_, events) = await client.GetJsonAsync("/v1/events?type=payment_intent.canceled");

        canceled.GetProperty("status").GetString().Should().Be("canceled");
        events.GetProperty("data").GetArrayLength().Should().Be(1);
        events.GetProperty("data")[0].GetProperty("id").GetString().Should().StartWith("evt_");
        events.GetProperty("data")[0].GetProperty("data").GetProperty("object").GetProperty("id").GetString().Should().Be(id);
    }

    [Fact]
    public async Task CheckoutSessionFlowsFromOpenToCompleteAndRefusesExpiryAfterwards()
    {
        var stripe = new FakeStripeHandler();
        var gateway = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);
        var expiry = DateTimeOffset.UtcNow.AddMinutes(60);

        var created = (await gateway.CreateCheckoutSessionAsync(stripe.Credentials, FakeStripeSamples.Checkout("paid-key", 2500, expiry))).Result!;
        var open = (await gateway.GetCheckoutSessionAsync(stripe.Credentials, created.SessionId)).Result!;
        stripe.CompleteCheckoutSession(created.SessionId);
        var complete = (await gateway.GetCheckoutSessionAsync(stripe.Credentials, created.SessionId)).Result!;
        var expireAfterPayment = await gateway.ExpireCheckoutSessionAsync(stripe.Credentials, created.SessionId, "expire-key");

        created.SessionId.Should().StartWith("cs_");
        open.Status.Should().Be("open");
        open.Url.Should().NotBeNullOrEmpty();
        open.AmountTotalMinorUnits.Should().Be(2500);
        open.ClientReferenceId.Should().Be("intent-paid-key");
        open.ExpiresAt!.Value.ToUnixTimeSeconds().Should().Be(expiry.ToUnixTimeSeconds());
        complete.Status.Should().Be("complete");
        complete.PaymentStatus.Should().Be("paid");
        complete.Url.Should().BeNull();
        complete.PaymentIntentId.Should().StartWith("pi_");
        expireAfterPayment.Code.Should().Be(FiatConsumerErrors.RailRefusedCode);
        stripe.EventTypes.Should().Contain(["payment_intent.succeeded", "checkout.session.completed"]);
    }

    [Fact]
    public async Task OpenCheckoutSessionExpiresAndAShortLifetimeIsRefusedLikeStripe()
    {
        var stripe = new FakeStripeHandler();
        var gateway = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);

        var tooShort = await gateway.CreateCheckoutSessionAsync(stripe.Credentials,
            FakeStripeSamples.Checkout("short-key", 2500, DateTimeOffset.UtcNow.AddMinutes(10)));
        var created = (await gateway.CreateCheckoutSessionAsync(stripe.Credentials, FakeStripeSamples.Checkout("ok-key"))).Result!;
        var expired = (await gateway.ExpireCheckoutSessionAsync(stripe.Credentials, created.SessionId, "expire-key")).Result!;

        tooShort.Code.Should().Be(FiatConsumerErrors.RailRefusedCode);
        stripe.CheckoutSessionCount.Should().Be(1);
        expired.Status.Should().Be("expired");
        expired.Url.Should().BeNull();
    }

    [Fact]
    public async Task PartialRefundsAccumulateListByPaymentAndRefuseOverRefund()
    {
        var stripe = new FakeStripeHandler();
        using var client = stripe.CreateClient();
        var paymentIntentId = await FakeStripeSamples.SettledPaymentIntentAsync(client, 1000);
        var otherPaymentIntentId = await FakeStripeSamples.SettledPaymentIntentAsync(client, 800);
        var gateway = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);

        var first = (await gateway.CreateRefundAsync(stripe.Credentials, paymentIntentId, 300, "intent-1", "k1")).Result!;
        var second = (await gateway.CreateRefundAsync(stripe.Credentials, paymentIntentId, 200, "intent-1", "k2")).Result!;
        await gateway.CreateRefundAsync(stripe.Credentials, otherPaymentIntentId, 100, "intent-2", "k3");
        var overRefund = await gateway.CreateRefundAsync(stripe.Credentials, paymentIntentId, 600, "intent-1", "k4");
        var listed = (await gateway.ListRefundsForPaymentAsync(stripe.Credentials, paymentIntentId)).Result!;
        var read = (await gateway.GetRefundAsync(stripe.Credentials, first.Id)).Result!;
        var (_, firstPage) = await client.GetJsonAsync($"/v1/refunds?limit=1&payment_intent={paymentIntentId}");

        listed.Refunds.Select(refund => refund.Id).Should().Equal(second.Id, first.Id);
        listed.HasMore.Should().BeFalse();
        read.Amount.Should().Be(300);
        read.IntentId.Should().Be("intent-1");
        overRefund.Code.Should().Be(FiatConsumerErrors.RailRefusedCode);
        firstPage.GetProperty("has_more").GetBoolean().Should().BeTrue();
        stripe.RefundCount.Should().Be(3);
        stripe.EventTypes.Count(type => type == "charge.refunded").Should().Be(3);
    }

    [Fact]
    public async Task TransfersListByGroupReverseInPartsAndRespectTheAvailableBalance()
    {
        var stripe = new FakeStripeHandler { EnforceBalance = true };
        stripe.SetBalance("usd", 5000);
        var gateway = new StripeConnectGateway(stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);
        var request = FakeStripeSamples.Transfer("transfer-key", 3000);

        var transfer = (await gateway.CreatePayoutTransferAsync(stripe.Credentials, request)).Result!;
        var insufficient = await gateway.CreatePayoutTransferAsync(stripe.Credentials, FakeStripeSamples.Transfer("transfer-key-2", 3000));
        var inGroup = (await gateway.ListTransfersByGroupAsync(stripe.Credentials, "azoa-payout-" + request.PayoutId)).Result!;
        var otherGroup = (await gateway.ListTransfersByGroupAsync(stripe.Credentials, "azoa-payout-other")).Result!;
        var partial = (await gateway.ReverseTransferAsync(stripe.Credentials, transfer.TransferId, 1000, request.PayoutId, "rev-1")).Result!;
        var afterPartial = (await gateway.GetTransferAsync(stripe.Credentials, transfer.TransferId)).Result!;
        await gateway.ReverseTransferAsync(stripe.Credentials, transfer.TransferId, 2000, request.PayoutId, "rev-2");
        var afterFull = (await gateway.GetTransferAsync(stripe.Credentials, transfer.TransferId)).Result!;
        var overReversal = await gateway.ReverseTransferAsync(stripe.Credentials, transfer.TransferId, 1, request.PayoutId, "rev-3");

        transfer.TransferId.Should().StartWith("tr_");
        transfer.Destination.Should().Be("acct_fake1");
        insufficient.Code.Should().Be(FiatPayoutErrors.AwaitingFundsCode);
        inGroup.Transfers.Should().ContainSingle().Which.TransferId.Should().Be(transfer.TransferId);
        otherGroup.Transfers.Should().BeEmpty();
        partial.Id.Should().StartWith("trr_");
        partial.TransferId.Should().Be(transfer.TransferId);
        afterPartial.AmountReversedMinorUnits.Should().Be(1000);
        afterPartial.Reversed.Should().BeFalse();
        afterFull.Reversed.Should().BeTrue();
        overReversal.Code.Should().Be(FiatPayoutErrors.PayoutRefusedCode);
        stripe.AvailableBalance("usd").Should().Be(5000);
        stripe.EventTypes.Count(type => type == "transfer.reversed").Should().Be(2);
    }

    [Fact]
    public async Task BalanceAndEventsListsAnswerWithStripeShapesAndPaging()
    {
        var stripe = new FakeStripeHandler();
        using var client = stripe.CreateClient();
        await FakeStripeSamples.SettledPaymentIntentAsync(client, 1000);
        await FakeStripeSamples.SettledPaymentIntentAsync(client, 700);

        var (_, balance) = await client.GetJsonAsync("/v1/balance");
        var (_, firstPage) = await client.GetJsonAsync("/v1/events?limit=1");
        var newest = firstPage.GetProperty("data")[0].GetProperty("id").GetString()!;
        var (_, secondPage) = await client.GetJsonAsync($"/v1/events?limit=1&starting_after={newest}");
        var (unknownStatus, unknown) = await client.GetJsonAsync("/v1/payment_intents/pi_missing");

        balance.GetProperty("object").GetString().Should().Be("balance");
        balance.GetProperty("available")[0].GetProperty("amount").GetInt64().Should().Be(1700);
        firstPage.GetProperty("has_more").GetBoolean().Should().BeTrue();
        secondPage.GetProperty("data")[0].GetProperty("id").GetString().Should().NotBe(newest);
        secondPage.GetProperty("has_more").GetBoolean().Should().BeFalse();
        unknownStatus.Should().Be(HttpStatusCode.NotFound);
        unknown.GetProperty("error").GetProperty("code").GetString().Should().Be("resource_missing");
    }

    [Fact]
    public async Task EveryGatewayCallIsRecordedWithHeadersAndDecodedForm()
    {
        var stripe = new FakeStripeHandler();
        var gateway = new StripeGateway(stripe.HttpClientFactory, NullLogger<StripeGateway>.Instance);

        await gateway.CreateCheckoutSessionAsync(stripe.Credentials, FakeStripeSamples.Checkout("recorded-key"));

        var call = stripe.Calls.Should().ContainSingle().Subject;
        call.Method.Should().Be(HttpMethod.Post);
        call.Path.Should().Be("/v1/checkout/sessions");
        call.IdempotencyKey.Should().Be("recorded-key");
        call.StripeVersion.Should().Be(StripeGateway.ApiVersion);
        call.FormValue("metadata[azoa_intent_id]").Should().Be("intent-recorded-key");
        call.FormValue("line_items[0][price_data][unit_amount]").Should().Be("2500");
        call.Outcome.Should().Be(FakeStripeOutcome.Applied);
    }
}
