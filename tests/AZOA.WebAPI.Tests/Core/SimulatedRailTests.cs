using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Blockchain.Simulated;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AZOA.WebAPI.Tests.Core;

/// <summary>The simulated-rail posture gate and per-chain routing (Providers/Blockchain/AGENTS.md §simulated-rail).</summary>
public sealed class SimulatedRailTests
{
    private static IConfigurationRoot Config(params (string Key, string? Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["Blockchain:Mode"] = "Live",
            ["Blockchain:DefaultNetwork"] = "Testnet",
            [SimulatedRail.EnabledConfigurationPath] = "true",
        };
        foreach (var (key, value) in settings) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    /// <summary>Every real-value signal the shared posture evaluator knows refuses the rail; nothing else does.</summary>
    [Theory]
    [InlineData(null, null, null, true)]
    [InlineData("Blockchain:Bridge:RealValueEnabled", "true", null, false)]
    [InlineData("Blockchain:DefaultNetwork", "Mainnet", null, false)]
    [InlineData("Blockchain:Chains:0:Mainnet:NodeUrl", "https://mainnet.example", "Blockchain:Chains:0:Mainnet:IsEnabled", false)]
    [InlineData("Fiat:Environment", "live", "Fiat:Enabled", false)]
    [InlineData("Commerce:Stripe:Live:RestrictedKey", "rk_live_x", null, false)]
    public void Posture_gate_refuses_the_rail_on_any_real_value_signal_at_boot(
        string? key, string? value, string? companionKey, bool available)
    {
        var settings = new List<(string, string?)>();
        if (key is not null) settings.Add((key, value));
        if (companionKey is not null) settings.Add((companionKey, "true"));
        var config = Config(settings.ToArray());

        SimulatedRail.Evaluate(config).Available.Should().Be(available);
        var boot = () => SimulatedRail.GuardStartup(config);
        if (available) boot.Should().NotThrow();
        else boot.Should().Throw<InvalidOperationException>().WithMessage($"*{SimulatedRail.EnabledConfigurationPath}*real-value posture*");
    }

    [Fact]
    public void Switch_off_never_blocks_boot_even_on_mainnet()
        => FluentActions.Invoking(() => SimulatedRail.GuardStartup(
                Config((SimulatedRail.EnabledConfigurationPath, "false"), ("Blockchain:DefaultNetwork", "Mainnet"))))
            .Should().NotThrow();

    [Theory]
    [InlineData("Simulated", "Algorand", "Live", true)]
    [InlineData("Algorand", "simulated", "Live", true)]
    [InlineData("Simulated", "Fiat.USD", "Live", true)]
    [InlineData("Simulated", "Simulated", "Live", false)]
    [InlineData("Algorand", "Solana", "Live", false)]
    [InlineData("Simulated", "Algorand", "Simulated", false)]
    public void Cross_rail_value_movement_is_refused_only_when_one_leg_is_simulated_on_a_live_node(
        string first, string second, string mode, bool refused)
        => (SimulatedRail.CrossRailRefusal(Config(("Blockchain:Mode", mode)), first, second) is not null).Should().Be(refused);

    [Fact]
    public void Factory_routes_only_the_simulated_chain_to_the_simulated_provider_and_rechecks_the_posture_on_every_call()
    {
        var config = Config();
        var factory = Factory(config);

        factory.GetProvider("Simulated", ChainNetwork.Testnet).Should().BeOfType<SimulatedBlockchainProvider>();
        factory.GetProvider("Algorand", ChainNetwork.Testnet).ChainType.Should().Be("Algorand");
        factory.Invoking(item => item.GetProvider("Simulated", ChainNetwork.Mainnet))
            .Should().Throw<InvalidOperationException>().WithMessage("*never binds Mainnet*");

        config["Blockchain:Bridge:RealValueEnabled"] = "true";
        factory.Invoking(item => item.GetProvider("Simulated", ChainNetwork.Testnet))
            .Should().Throw<SimulatedRailUnavailableException>()
            .Which.Decision.RefusalCode.Should().Be(SimulatedRail.RealValuePostureCode);
        factory.GetProvider("Algorand", ChainNetwork.Testnet).ChainType.Should().Be("Algorand", "live rails are untouched");
    }

    [Fact]
    public void A_chains_entry_cannot_route_the_simulated_chain_on_a_live_node_without_the_switch()
    {
        var factory = Factory(Config(
            (SimulatedRail.EnabledConfigurationPath, "false"),
            ("Blockchain:Chains:1:ChainType", "Simulated"), ("Blockchain:Chains:1:Testnet:IsEnabled", "true")));

        factory.TryGetRailProvider("Simulated", RailEnvironment.ForChain(ChainNetwork.Testnet), out _).Should().BeFalse();
        factory.Invoking(item => item.GetProvider("Simulated", ChainNetwork.Testnet))
            .Should().Throw<SimulatedRailUnavailableException>()
            .Which.Decision.RefusalCode.Should().Be(SimulatedRail.DisabledCode);
    }

    private static BlockchainProviderFactory Factory(IConfigurationRoot config)
    {
        config["Blockchain:Chains:0:ChainType"] = "Algorand";
        config["Blockchain:Chains:0:Testnet:IsEnabled"] = "true";
        return new BlockchainProviderFactory(
        [
            new BlockchainProviderRegistration("Algorand", () =>
            {
                var live = new Mock<IBlockchainProvider>();
                live.SetupGet(provider => provider.ChainType).Returns("Algorand");
                return live.Object;
            }),
            new BlockchainProviderRegistration("Simulated",
                () => new SimulatedBlockchainProvider(config, NullLogger<SimulatedBlockchainProvider>.Instance)),
        ], config);
    }
}
