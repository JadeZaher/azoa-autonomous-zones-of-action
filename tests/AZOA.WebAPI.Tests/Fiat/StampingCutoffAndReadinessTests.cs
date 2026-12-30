// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Core;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Services.Fiat.OffRamp;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using AZOA.WebAPI.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AZOA.WebAPI.Tests.Fiat;

/// <summary>
/// The payout-account flow against FakeStripe through the real service and gateway: a create replays the bytes of its
/// first attempt across the stamping cutoff, and funding needs transfers active and payouts enabled.
/// </summary>
public sealed class StampingCutoffAndReadinessTests
{
    private const string ReturnOrigin = "https://app.example.test";
    private static readonly DateTimeOffset Start = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_create_first_attempted_before_the_cutoff_is_replayed_with_identical_parameters_after_it()
    {
        var harness = new Harness();
        var oldMember = Guid.NewGuid();

        // Deployed with the cutoff unset: the first attempt goes out in the old shape (Stripe refuses it, as it did).
        await harness.Service.BeginSetupAsync(oldMember, tenantId: null);
        harness.Fiat.BrandStampingStartedAt = Start.AddMinutes(30);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await harness.Service.BeginSetupAsync(oldMember, tenantId: null);

        var creates = harness.Stripe.CallsTo(HttpMethod.Post, "/v1/accounts");
        creates.Should().HaveCount(2);
        creates[1].IdempotencyKey.Should().Be(creates[0].IdempotencyKey);
        creates[1].Form.Should().Equal(creates[0].Form, "a replay must send the bytes of its first attempt (Stripe answers idempotency_error otherwise)");
        creates[1].Form.Select(pair => pair.Key).Should().Contain("type").And.NotContain("metadata[eb_brand]");

        // A member whose first attempt starts after the cutoff gets the new shape and the stamp.
        var newMember = Guid.NewGuid();
        var opened = await harness.Service.BeginSetupAsync(newMember, tenantId: null);
        opened.IsError.Should().BeFalse(opened.Message);
        var fresh = harness.Stripe.CallsTo(HttpMethod.Post, "/v1/accounts").Last();
        fresh.Form.Select(pair => pair.Key).Should().NotContain("type");
        fresh.FormValue("metadata[eb_brand]").Should().Be("azoa");
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task A_cash_out_needs_transfers_active_and_payouts_enabled_and_sends_no_transfer_otherwise(
        bool transfersActive, bool payoutsEnabled, bool ready)
    {
        var harness = new Harness { BrandStamping = true };
        var member = Guid.NewGuid();
        var opened = await harness.Service.BeginSetupAsync(member, tenantId: null);
        opened.IsError.Should().BeFalse(opened.Message);
        harness.Stripe.SetAccountCapabilities(harness.Stripe.AccountIds.Single(), transfersActive, payoutsEnabled);

        var verdict = await harness.Service.RequireReadyAccountAsync(member);
        var status = await harness.Service.GetStatusAsync(member);

        verdict.IsError.Should().Be(!ready);
        status.Result!.ReadyToReceive.Should().Be(ready);
        // The cash-out is admitted (an account id comes back) only when ready; a refusal precedes any transfer.
        (verdict.Result is not null && !verdict.IsError).Should().Be(ready);
        harness.Stripe.CallsTo(HttpMethod.Post, "/v1/transfers").Should().BeEmpty();
    }

    private sealed class Harness
    {
        public FakeStripeHandler Stripe { get; } = new();
        public Clock Clock { get; } = new(Start);
        public FiatOptions Fiat { get; } = new();
        public PayoutAccountService Service { get; }

        public bool BrandStamping { set => Fiat.BrandStampingStartedAt = value ? Start.AddYears(-1) : null; }

        public Harness()
        {
            Fiat.Enabled = true;
            Fiat.Environment = RailEnvironmentNames.Test;
            Fiat.ApiBaseUrl = FakeStripeHandler.BaseUrl;
            Fiat.Test.IsEnabled = true;
            Fiat.Test.SecretKey = FakeStripeHandler.SecretKey;
            Fiat.Test.WebhookSecret = "whsec_cutoff_fixture";
            Fiat.Checkout.AllowedReturnOrigins.Add(ReturnOrigin);
            var offRamp = new OffRampOptions
            {
                Enabled = true,
                OnboardingReturnUrl = ReturnOrigin + "/payout/return",
                OnboardingRefreshUrl = ReturnOrigin + "/payout/refresh",
            };
            var connect = new StripeConnectGateway(Stripe.HttpClientFactory, NullLogger<StripeConnectGateway>.Instance);
            Service = new PayoutAccountService(Fiat, offRamp, connect, new InMemoryHostedSessionStore(),
                NullLogger<PayoutAccountService>.Instance, Clock);
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
