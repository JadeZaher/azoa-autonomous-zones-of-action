using System.Net.Http.Json;
using AZOA.WebAPI.IntegrationTests.Http.Infrastructure;
using AZOA.WebAPI.Services.Fiat.OffRamp;
using FluentAssertions;

namespace AZOA.WebAPI.IntegrationTests.Http;

/// <summary>
/// A member opens a payout account through the real controller and service; Stripe is FakeStripe, which refuses the
/// legacy account <c>type</c> as real Stripe does on the Escherbridge platform. See <c>Http/AGENTS.md</c> section flows.
/// </summary>
public sealed class PayoutAccountSetupFlowTests(HttpFlowWebApplicationFactory factory) : HttpFlowTestBase(factory)
{
    [Fact]
    public async Task A_member_gets_an_onboarding_link_for_a_managed_risk_account_and_is_ready_once_Stripe_activates_transfers()
    {
        var member = Guid.NewGuid();
        using var client = Factory.CreateAuthenticatedClientForUser(member);

        using var setup = await client.PostAsync($"api/fiat/payouts/{member}/account", content: null);
        var started = await ReadOkAsync<PayoutAccountStatus>(setup);

        started.AccountOpened.Should().BeTrue();
        started.ReadyToReceive.Should().BeFalse();
        started.SetupUrl.Should().StartWith("https://connect.fake-stripe.test/setup/");
        var create = Flow.Stripe.Fake.CallsTo(HttpMethod.Post, "/v1/accounts").Where(call => call.Path == "/v1/accounts").Should().ContainSingle().Which;
        create.Form.Select(pair => pair.Key).Should().NotContain("type");
        create.FormValue("controller[losses][payments]").Should().Be("stripe");
        create.FormValue("controller[fees][payer]").Should().Be("application");
        create.FormValue("metadata[eb_brand]").Should().Be("azoa");
        create.FormValue("metadata[eb_kind]").Should().Be("connected_account");
        create.FormValue("metadata[eb_ref]").Should().NotBeNullOrWhiteSpace("the stamp names the admission row that opened the account");

        // Stripe reports this account as type "none"; once the person finishes onboarding it is ready to be paid.
        Flow.Stripe.Fake.CompleteAccountOnboarding(Flow.Stripe.Fake.AccountIds.Single());
        using var status = await client.GetAsync($"api/fiat/payouts/{member}/account");
        var ready = await ReadOkAsync<PayoutAccountStatus>(status);
        ready.ReadyToReceive.Should().BeTrue();
        ready.SetupUrl.Should().BeNull();

        // A transfer needs the transfers capability; payouts_enabled alone does not make the account receivable.
        var account = Flow.Stripe.Fake.AccountIds.Single();
        Flow.Stripe.Fake.SetAccountCapabilities(account, transfersActive: false, payoutsEnabled: true);
        (await ReadOkAsync<PayoutAccountStatus>(await client.GetAsync($"api/fiat/payouts/{member}/account"))).ReadyToReceive.Should().BeFalse();
        Flow.Stripe.Fake.SetAccountCapabilities(account, transfersActive: true, payoutsEnabled: false);
        (await ReadOkAsync<PayoutAccountStatus>(await client.GetAsync($"api/fiat/payouts/{member}/account"))).ReadyToReceive.Should().BeTrue();
    }
}
