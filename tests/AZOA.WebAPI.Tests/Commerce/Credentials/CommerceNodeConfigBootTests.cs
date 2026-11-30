// SPDX-License-Identifier: UNLICENSED
// Boot check for Commerce:Stripe node slots: a wrong-shaped key or secret stops the host, and the message carries no secret.

using AZOA.WebAPI.Services.Commerce.Credentials;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Tests.Commerce.Credentials;

public sealed class CommerceNodeConfigBootTests
{
    public static TheoryData<string, string> RefusedAtBoot => new()
    {
        { "Commerce:Stripe:test:RestrictedKey", "sk_test_SENTINEL_secret" },
        { "Commerce:Stripe:test:RestrictedKey", "rk_live_SENTINEL_wrong_env" },
        { "Commerce:Stripe:live:RestrictedKey", "rk_test_SENTINEL_wrong_env" },
        { "Commerce:Stripe:live:RestrictedKeyNext", "sk_live_SENTINEL_secret" },
        { "Commerce:Stripe:test:AccountWebhookSecret", "SENTINEL_not_whsec" },
        { "Commerce:Stripe:test:BrokerAccountId", "SENTINEL_not_acct" },
    };

    [Theory]
    [MemberData(nameof(RefusedAtBoot))]
    public async Task A_wrong_shaped_slot_refuses_boot_without_echoing_the_value(string slot, string value)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Commerce:Stripe:test:BrokerAccountId"] = "acct_broker",
            ["Commerce:Stripe:live:BrokerAccountId"] = "acct_broker",
            [slot] = value,
        };

        var boot = () => StartAsync(settings);

        var failure = (await boot.Should().ThrowAsync<OptionsValidationException>()).Which;
        failure.Message.Should().Contain(slot).And.NotContain("SENTINEL");
    }

    [Fact]
    public async Task Correct_or_empty_slots_boot()
    {
        await StartAsync(new Dictionary<string, string?>());
        await StartAsync(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:test:RestrictedKey"] = "rk_test_ok",
            ["Commerce:Stripe:test:RestrictedKeyNext"] = "rk_test_next",
            ["Commerce:Stripe:test:BrokerAccountId"] = "acct_broker",
            ["Commerce:Stripe:test:ConnectWebhookSecret"] = "whsec_ok",
        });
    }

    private static async Task StartAsync(Dictionary<string, string?> settings)
    {
        using var host = new HostBuilder()
            .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(settings))
            .ConfigureServices((context, services) => services.AddCommerceCredentials(context.Configuration, runHealthWorker: false))
            .Build();
        await host.StartAsync();
        await host.StopAsync();
    }
}
