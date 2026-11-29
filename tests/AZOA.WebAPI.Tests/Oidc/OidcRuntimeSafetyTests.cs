using AZOA.WebAPI.Services.Oidc;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;

namespace AZOA.WebAPI.Tests.Oidc;

/// <summary>Startup refuses an OIDC provider whose signing keys would be orphaned or whose issuer is unusable; local and test hosts stay open.</summary>
public sealed class OidcRuntimeSafetyTests
{
    private static IHostEnvironment Environment(string name)
    {
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(e => e.EnvironmentName).Returns(name);
        return environment.Object;
    }

    private static IConfiguration Configuration(bool keyRing = true, bool issuer = true) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Oidc:Issuer"] = issuer ? "https://issuer.azoa.test" : null,
            ["Oidc:FrontendBaseUrl"] = "https://app.azoa.test",
            ["Oidc:PairwiseSecret"] = new string('s', 40),
            ["DataProtection:KeyRingPath"] = keyRing ? "/app/data/data-protection-keys" : null,
        }).Build();

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("Demo")]
    public void Strict_environments_refuse_to_boot_without_a_durable_key_ring_or_an_https_issuer(string environment)
    {
        var withoutRing = () => OidcRuntimeSafety.GuardStartup(Environment(environment), Configuration(keyRing: false));
        var withoutIssuer = () => OidcRuntimeSafety.GuardStartup(Environment(environment), Configuration(issuer: false));
        var complete = () => OidcRuntimeSafety.GuardStartup(Environment(environment), Configuration());

        withoutRing.Should().Throw<InvalidOperationException>().WithMessage("*DataProtection:KeyRingPath*");
        withoutIssuer.Should().Throw<InvalidOperationException>().WithMessage("*Oidc:Issuer*");
        complete.Should().NotThrow();
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("IntegrationTest")]
    [InlineData("Testing")]
    public void Local_and_test_hosts_boot_without_any_oidc_configuration(string environment)
        => ((Action)(() => OidcRuntimeSafety.GuardStartup(Environment(environment), new ConfigurationBuilder().Build()))).Should().NotThrow();
}
