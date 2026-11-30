using AZOA.WebAPI.Providers.Fiat;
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
}
