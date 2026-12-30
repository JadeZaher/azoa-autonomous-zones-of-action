// SPDX-License-Identifier: UNLICENSED
// Node config: a malformed slot disables commerce (host still starts, one critical log without the value); composition rules.

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Tests.Commerce.Persistence;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;

namespace AZOA.WebAPI.Tests.Commerce.Credentials;

/// <summary>Like <see cref="RealSurrealFactAttribute"/>, for theories.</summary>
public sealed class RealSurrealTheoryAttribute : TheoryAttribute
{
    public RealSurrealTheoryAttribute()
    {
        if (CommerceSurrealFixture.Reachable || Environment.GetEnvironmentVariable("AZOA_REQUIRE_REAL_SURREAL") == "1") return;
        Skip = $"SurrealDB not reachable at {CommerceSurrealFixture.Endpoint}";
    }
}

public sealed class CommerceNodeConfigBootTests
{
    public static TheoryData<string, string> Malformed => new()
    {
        { "Commerce:Stripe:test:RestrictedKey", "sk_live_SENTINEL_wrong_env" },
        { "Commerce:Stripe:test:RestrictedKey", "rk_live_SENTINEL_wrong_env" },
        { "Commerce:Stripe:live:RestrictedKey", "rk_test_SENTINEL_wrong_env" },
        { "Commerce:Stripe:live:RestrictedKeyNext", "pk_live_SENTINEL_publishable" },
        { "Commerce:Stripe:test:AccountWebhookSecret", "SENTINEL_not_whsec" },
        { "Commerce:Stripe:test:BrokerAccountId", "SENTINEL_not_acct" },
        { "Commerce:Stripe:ApiBaseUrl", "https://SENTINEL.example" },
        { "Commerce:Stripe:RequestTimeoutSeconds", "SENTINEL_not_a_number" },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task A_malformed_slot_disables_commerce_without_stopping_the_host_or_logging_the_value(string slot, string value)
    {
        var logs = new CapturedLogs();
        var settings = Valid();
        settings[slot] = value;
        using var host = Host(settings, logs);

        await host.StartAsync();

        var resolution = await host.Services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>()
            .ResolveNodeAsync("test", CommerceNodeCommand.BalanceCheck);
        resolution.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.Misconfigured);
        host.Services.GetRequiredService<ICommerceCredentialResolver>().BrokerWebhookSecrets("test", CommerceBrokerEndpoint.Account).Should().BeEmpty();
        var critical = logs.Lines.Where(line => line.Level == LogLevel.Critical).ToList();
        critical.Should().ContainSingle().Which.Message.Should().Contain(slot.EndsWith("RequestTimeoutSeconds") ? "could not be bound" : slot.Split(':')[^1]).And.NotContain("SENTINEL");
        logs.Lines.Should().NotContain(line => line.Message.Contains("SENTINEL"));
        await host.StopAsync();
    }

    [Theory]
    [InlineData("test", "sk_test_valid_key", true)]
    [InlineData("test", "rk_test_valid_key", true)]
    [InlineData("live", "sk_live_valid_key", true)]
    [InlineData("live", "rk_live_valid_key", true)]
    [InlineData("test", "sk_live_wrong_env", false)]
    [InlineData("live", "sk_test_wrong_env", false)]
    public void Both_secret_and_restricted_keys_for_the_matching_environment_pass_validation(string environment, string key, bool expectedValid)
    {
        var options = new CommerceStripeNodeOptions();
        var slots = options.For(environment)!;
        slots.RestrictedKey = key;
        slots.BrokerAccountId = "acct_broker";

        var failures = CommerceStripeNodeOptionsRules.Failures(options, allowNonStripeApiBaseUrl: false);
        if (expectedValid)
            failures.Should().BeEmpty();
        else
            failures.Should().ContainSingle();
    }

    [Fact]
    public async Task No_configuration_key_can_unpin_the_stripe_base_url_in_production()
    {
        var settings = Valid();
        settings["Commerce:Stripe:ApiBaseUrl"] = "https://attacker.example";
        settings["Commerce:Stripe:AllowNonStripeApiBaseUrl"] = "true";
        settings["Commerce__Stripe__AllowNonStripeApiBaseUrl"] = "true";
        using var host = new HostBuilder()
            .UseEnvironment(Environments.Production)
            .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(settings))
            .ConfigureServices((context, services) =>
            {
                services.AddScoped<ICommerceBindingReader, NoBindings>();
                services.AddCommerceCredentials(context.Configuration, runHealthWorker: false);
            })
            .Build();
        await host.StartAsync();

        var resolution = await host.Services.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>()
            .ResolveNodeAsync("test", CommerceNodeCommand.BalanceCheck);

        resolution.Refusal!.Code.Should().Be(CommerceCredentialRefusalCode.Misconfigured);
        await host.StopAsync();
    }

    [Fact]
    public async Task Broker_webhook_secrets_are_per_environment_current_then_previous_and_empty_when_unconfigured()
    {
        var settings = Valid();
        settings["Commerce:Stripe:test:AccountWebhookSecret"] = "whsec_test_account_now";
        settings["Commerce:Stripe:test:AccountWebhookSecretPrevious"] = "whsec_test_account_before";
        settings["Commerce:Stripe:test:ConnectWebhookSecret"] = "whsec_test_connect_now";
        settings["Commerce:Stripe:live:AccountWebhookSecret"] = "whsec_live_account_now";
        using var host = Host(settings, new CapturedLogs());
        await host.StartAsync();
        var resolver = host.Services.GetRequiredService<ICommerceCredentialResolver>();

        resolver.BrokerWebhookSecrets("test", CommerceBrokerEndpoint.Account).Should().Equal("whsec_test_account_now", "whsec_test_account_before");
        resolver.BrokerWebhookSecrets("test", CommerceBrokerEndpoint.Connect).Should().Equal("whsec_test_connect_now");
        resolver.BrokerWebhookSecrets("live", CommerceBrokerEndpoint.Account).Should().Equal("whsec_live_account_now");
        resolver.BrokerWebhookSecrets("live", CommerceBrokerEndpoint.Connect).Should().BeEmpty();
        resolver.BrokerWebhookSecrets("staging", CommerceBrokerEndpoint.Account).Should().BeEmpty();
        await host.StopAsync();
    }

    [Fact]
    public void Two_key_sources_for_one_mode_fail_at_composition_and_UseCommerceKeySource_replaces_instead()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddCommerceCredentials(new ConfigurationBuilder().AddInMemoryCollection(Valid()).Build(), runHealthWorker: false);
        services.AddScoped<ICommerceBindingReader, NoBindings>();
        services.AddSingleton<ICommerceKeySource>(new TestOwnKeysSource());
        using (var doubled = services.BuildServiceProvider())
            FluentActions.Invoking(() => doubled.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>())
                .Should().Throw<InvalidOperationException>().WithMessage("*own_keys*");

        var replaced = new ServiceCollection().AddLogging();
        replaced.AddCommerceCredentials(new ConfigurationBuilder().AddInMemoryCollection(Valid()).Build(), runHealthWorker: false);
        replaced.AddScoped<ICommerceBindingReader, NoBindings>();
        replaced.UseCommerceKeySource(new TestOwnKeysSource());
        using var single = replaced.BuildServiceProvider();
        single.CreateScope().ServiceProvider.GetRequiredService<ICommerceCredentialResolver>().Should().NotBeNull();
    }

    private static Dictionary<string, string?> Valid() => new()
    {
        ["Commerce:Stripe:test:RestrictedKey"] = "rk_test_ok",
        ["Commerce:Stripe:test:BrokerAccountId"] = "acct_broker",
        ["Commerce:Stripe:live:BrokerAccountId"] = "acct_broker_live",
    };

    private static IHost Host(Dictionary<string, string?> settings, CapturedLogs logs) => new HostBuilder()
        .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(settings))
        .ConfigureLogging(logging => logging.AddProvider(logs))
        .ConfigureServices((context, services) =>
        {
            services.AddScoped<ICommerceBindingReader, NoBindings>();
            services.AddCommerceCredentials(context.Configuration, runHealthWorker: false);
        })
        .Build();

    /// <summary>Node commands read no binding row; this reader stands in for SurrealDB in the no-database tests.</summary>
    private sealed class NoBindings : ICommerceBindingReader
    {
        public Task<CommerceCredentialBinding?> GetAsync(string bindingKey, CancellationToken ct) => Task.FromResult<CommerceCredentialBinding?>(null);

        public Task<IReadOnlyList<CommerceCredentialBinding>> FindActiveAsync(string subProductId, string environment, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CommerceCredentialBinding>>([]);

        public Task<CommerceRowBinding?> GetParentAsync(string table, string key, CancellationToken ct) => Task.FromResult<CommerceRowBinding?>(null);
    }
}
