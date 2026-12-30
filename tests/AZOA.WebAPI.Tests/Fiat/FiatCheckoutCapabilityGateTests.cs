// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Stripe;
using FluentAssertions;
using Xunit;

namespace AZOA.WebAPI.Tests.Fiat;

/// <summary>
/// The per-checkout credit probe runs in the TEST environment as it does live: a sandbox card that clears into an unpriced node or an
/// exhausted partition parks the lot Stuck exactly like a real one. Driven through the checkout controller over the real rail and the
/// real hosted-session store; only Stripe's HTTP is fake.
/// </summary>
public sealed class FiatCheckoutCapabilityGateTests
{
    [Fact]
    public async Task A_test_mode_checkout_on_a_node_with_a_price_and_a_partition_opens_a_payment_page()
    {
        var harness = new FiatCheckoutHarness();
        var subject = Guid.NewGuid();

        var (http, body) = FiatCheckoutHarness.Unwrap(await harness.StartAsync(subject, "creditable"));

        http.Should().Be(200, body.Message);
        body.Result!.PaymentUrl.Should().NotBeNull();
        harness.Stripe.SessionsCreated.Should().Be(1);
    }

    [Theory]
    [InlineData("no node price", false, true)]
    [InlineData("exhausted partition", true, false)]
    public async Task A_test_mode_checkout_the_node_could_not_credit_is_refused_before_anything_is_written_or_charged(
        string situation, bool priceRegistered, bool partitionHasUnits)
    {
        var harness = new FiatCheckoutHarness();
        harness.Readiness.NodePriceRegistered = priceRegistered;
        harness.Readiness.PartitionHasUnits = partitionHasUnits;
        var subject = Guid.NewGuid();

        var (http, body) = FiatCheckoutHarness.Unwrap(await harness.StartAsync(subject, "uncreditable"));

        http.Should().Be(503, situation);
        body.Code.Should().Be(FiatConsumerErrors.RailUnavailableCode, situation);
        body.Message.Should().NotContain("price").And.NotContain("partition", "the payer gets the consumer-safe answer, not the operator's reason");
        harness.Stripe.SessionsCreated.Should().Be(0, "no payment page may exist for a payment nothing can credit");
        (await harness.RowForKeyAsync(subject, "uncreditable")).Should().BeNull("a refusal leaves no claimed intent behind");
    }
}
