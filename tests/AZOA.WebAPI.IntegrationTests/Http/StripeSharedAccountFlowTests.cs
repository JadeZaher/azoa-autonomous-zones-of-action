using System.Net;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Http.Infrastructure;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Fiat;
using AZOA.WebAPI.Services.Fiat.OnRamp;
using AZOA.WebAPI.Services.Fiat.Reversal;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using FluentAssertions;
using SurrealForge.Client;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.IntegrationTests.Http;

/// <summary>
/// Three brands share one Stripe account and this node's one webhook endpoint hears all of them. A refund on another
/// brand's charge must leave no reversal in this node's books; this node's own charges behave as before.
/// See <c>Services/Fiat/AGENTS.md</c> section shared-account-ownership and <c>Http/AGENTS.md</c> section flows.
/// </summary>
public sealed class StripeSharedAccountFlowTests(HttpFlowWebApplicationFactory factory) : HttpFlowTestBase(factory)
{
    [Fact]
    public async Task A_refund_on_another_brands_charge_is_acknowledged_and_never_reaches_this_nodes_books()
    {
        var charge = await RefundedChargeAsync(("metadata[eb_brand]", "aevani"));

        using var delivery = await PostStripeWebhookAsync(charge.EventBody);

        await ShouldReturnAsync(delivery, HttpStatusCode.Accepted);
        (await ReversalsAsync(charge.ChargeId)).Should().BeEmpty("a foreign refund opens nothing in the operator's books");
        (await InboxAsync(charge.EventBody)).Status.Should().Be(FiatEventStatuses.Ignored);
    }

    [Fact]
    public async Task A_refund_on_this_nodes_own_charge_still_opens_a_reversal()
    {
        var charge = await RefundedChargeAsync(("metadata[eb_brand]", "azoa"));
        await SeedIssuedLotAsync(charge);

        using var delivery = await PostStripeWebhookAsync(charge.EventBody);

        await ShouldReturnAsync(delivery, HttpStatusCode.OK);
        var reversal = (await ReversalsAsync(charge.ChargeId)).Should().ContainSingle().Which;
        reversal.AmountMinorUnits.Should().Be(1_200);
        reversal.Status.Should().NotBe(FiatReversalStatuses.Unmatched, "the units this charge bought have to be unwound");
    }

    [Fact]
    public async Task A_refund_on_an_unstamped_unknown_charge_still_lands_unmatched_for_the_operator()
    {
        // Objects from before stamping existed may be this node's own, so the operator keeps seeing them.
        var charge = await RefundedChargeAsync();

        using var delivery = await PostStripeWebhookAsync(charge.EventBody);

        await ShouldReturnAsync(delivery, HttpStatusCode.OK);
        var reversal = (await ReversalsAsync(charge.ChargeId)).Should().ContainSingle().Which;
        reversal.Status.Should().Be(FiatReversalStatuses.Unmatched);
        reversal.AmountMinorUnits.Should().Be(1_200);
    }

    [Fact]
    public async Task A_Stripe_lookup_failure_while_classifying_is_retried_and_never_taken_for_foreign()
    {
        var charge = await RefundedChargeAsync(("metadata[eb_brand]", "glitxz"));
        Flow.Stripe.Fake.InjectFault(HttpMethod.Get, "/v1/charges/", FakeStripeFault.ServerErrorBeforeApply);

        using var first = await PostStripeWebhookAsync(charge.EventBody);
        await ShouldReturnAsync(first, HttpStatusCode.InternalServerError);
        (await InboxAsync(charge.EventBody)).Status.Should().Be(FiatEventStatuses.Failed, "Stripe retries a failed delivery");

        using var retry = await PostStripeWebhookAsync(charge.EventBody);
        await ShouldReturnAsync(retry, HttpStatusCode.Accepted);
        (await InboxAsync(charge.EventBody)).Status.Should().Be(FiatEventStatuses.Ignored);
        (await ReversalsAsync(charge.ChargeId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_refund_on_a_charge_Stripe_does_not_hold_is_retried_never_dropped()
    {
        // resource_missing on a shared account means these credentials point at the wrong account or mode: this node's own refunds
        // would look exactly like this, so the delivery stays retryable.
        var gone = RefundEvent("ch_flow_gone_" + Guid.NewGuid().ToString("N"), "pi_flow_gone_" + Guid.NewGuid().ToString("N"));

        using var delivery = await PostStripeWebhookAsync(gone.Body);

        await ShouldReturnAsync(delivery, HttpStatusCode.InternalServerError);
        (await InboxAsync(gone.Body)).Status.Should().Be(FiatEventStatuses.Failed);
        (await ReversalsAsync(gone.ChargeId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_refund_on_a_charge_stamped_azoa_with_no_row_still_lands_unmatched()
    {
        // Pins the direction of the stamp comparison: an own stamp is never "foreign", with or without a row.
        var charge = await RefundedChargeAsync(("metadata[eb_brand]", "azoa"));

        using var delivery = await PostStripeWebhookAsync(charge.EventBody);

        await ShouldReturnAsync(delivery, HttpStatusCode.OK);
        (await ReversalsAsync(charge.ChargeId)).Should().ContainSingle().Which.Status.Should().Be(FiatReversalStatuses.Unmatched);
    }

    [Fact]
    public async Task A_dispute_on_another_brands_charge_is_acknowledged_and_opens_no_reversal()
    {
        var charge = await DisputedChargeAsync(("metadata[eb_brand]", "aevani"));

        using var delivery = await PostStripeWebhookAsync(charge.EventBody);

        await ShouldReturnAsync(delivery, HttpStatusCode.Accepted);
        (await ReversalsAsync(charge.ChargeId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_dispute_on_this_nodes_own_charge_is_recorded_as_before()
    {
        var charge = await DisputedChargeAsync(("metadata[eb_brand]", "azoa"));
        await SeedIssuedLotAsync(charge);

        using var delivery = await PostStripeWebhookAsync(charge.EventBody);

        await ShouldReturnAsync(delivery, HttpStatusCode.OK);
        var reversal = (await ReversalsAsync(charge.ChargeId)).Should().ContainSingle().Which;
        reversal.Kind.Should().Be(FiatReversalKinds.Dispute);
        reversal.Status.Should().NotBe(FiatReversalStatuses.Unmatched);
    }

    /// <summary>A settled 2,500 charge (stamped as given) refunded by 1,200, plus the webhook body Stripe would send for it.</summary>
    private async Task<RefundedCharge> RefundedChargeAsync(params (string Name, string Value)[] metadata)
    {
        using var stripe = Flow.Stripe.Fake.CreateClient();
        var form = new List<(string Name, string Value)> { ("amount", "2500"), ("currency", "usd"), ("confirm", "true") };
        form.AddRange(metadata);
        var (_, paymentIntent) = await stripe.PostFormAsync("/v1/payment_intents", null, form.ToArray());
        var paymentIntentId = paymentIntent.GetProperty("id").GetString()!;
        var chargeId = paymentIntent.GetProperty("latest_charge").GetString()!;
        await stripe.PostFormAsync("/v1/refunds", null, ("payment_intent", paymentIntentId), ("amount", "1200"));
        return new RefundedCharge(chargeId, paymentIntentId, Flow.Stripe.Fake.LastEventBody("charge.refunded"));
    }

    /// <summary>A settled 2,500 charge (stamped as given) with a dispute opened on it, plus the webhook body for the dispute.</summary>
    private async Task<RefundedCharge> DisputedChargeAsync(params (string Name, string Value)[] metadata)
    {
        using var stripe = Flow.Stripe.Fake.CreateClient();
        var form = new List<(string Name, string Value)> { ("amount", "2500"), ("currency", "usd"), ("confirm", "true") };
        form.AddRange(metadata);
        var (_, paymentIntent) = await stripe.PostFormAsync("/v1/payment_intents", null, form.ToArray());
        var paymentIntentId = paymentIntent.GetProperty("id").GetString()!;
        Flow.Stripe.Fake.OpenDispute(paymentIntentId);
        return new RefundedCharge(paymentIntent.GetProperty("latest_charge").GetString()!, paymentIntentId,
            Flow.Stripe.Fake.LastEventBody("charge.dispute.created"));
    }

    private static (string ChargeId, string Body) RefundEvent(string chargeId, string paymentIntentId)
        => (chargeId, JsonSerializer.Serialize(new
        {
            id = "evt_flow_" + Guid.NewGuid().ToString("N"), @object = "event", api_version = "2024-06-20",
            created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), livemode = false, type = "charge.refunded",
            data = new { @object = new { id = chargeId, @object = "charge", payment_intent = paymentIntentId, metadata = new { } } },
        }));

    private async Task SeedIssuedLotAsync(RefundedCharge charge)
    {
        var intentKey = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        await WriteAsync(SurrealWriter.Create(new OnRampLot
        {
            Id = OnRampLot.RecordIdFor(intentKey),
            IntentId = SurrealLink.ToLink(HostedSession.SchemaNameConst, intentKey)!,
            SubjectUserId = SurrealLink.ToLink(User.SchemaNameConst, Guid.NewGuid().ToString("N"))!,
            ChainType = "algorand", AssetId = "1001", ChainNetwork = "testnet", Environment = "test",
            QuantityBaseUnits = "2500000", GrossQuantityBaseUnits = "2500000", FiatMinorUnits = 2_500, CurrencyCode = "USD",
            SourcePaymentIntentId = charge.PaymentIntentId, SourceChargeId = charge.ChargeId,
            Status = OnRampLotStatuses.Issued, IssuedAt = now, CreatedAt = now, UpdatedAt = now,
        }));
    }

    private Task<IReadOnlyList<FiatReversal>> ReversalsAsync(string chargeId)
        => RowsAsync(SurrealQuery<FiatReversal>.From().Where(row => row.ChargeId == chargeId));

    private async Task<FiatEvent> InboxAsync(string eventBody)
    {
        var eventId = JsonDocument.Parse(eventBody).RootElement.GetProperty("id").GetString()!;
        return (await RowsAsync(SurrealQuery<FiatEvent>.From().Where(row => row.ProviderEventId == eventId))).Single();
    }

    private sealed record RefundedCharge(string ChargeId, string PaymentIntentId, string EventBody);
}
