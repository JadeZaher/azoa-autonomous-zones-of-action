using AZOA.WebAPI.Services.OperatorAttestation;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AZOA.WebAPI.Tests.OperatorAttestation;

/// <summary>The one predicate that decides whether operator attestation may be created or honoured.</summary>
public class OperatorAttestationPostureTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value))
            .Build();

    public static TheoryData<string[], bool, string> Cases => new()
    {
        // Simulated execution, nothing armed.
        { ["Blockchain:Mode=Simulated"], true, "simulated" },
        // Live execution on a test network with mainnet disabled.
        { ["Blockchain:Mode=Live", "Blockchain:DefaultNetwork=Testnet"], true, "test-network" },
        // Absent configuration defaults to Live + Devnet: a test network.
        { [], true, "test-network" },
        // Real-value bridging armed beats everything, even a simulated chain.
        { ["Blockchain:Mode=Simulated", "Blockchain:Bridge:RealValueEnabled=true"], false, "real-value:real-value-bridging" },
        // Live fiat armed.
        { ["Blockchain:Mode=Simulated", "Fiat:Enabled=true", "Fiat:Environment=live"], false, "real-value:live-fiat" },
        // Test-mode fiat does not arm anything.
        { ["Blockchain:Mode=Simulated", "Fiat:Enabled=true", "Fiat:Environment=test"], true, "simulated" },
        // Mainnet as the default network on a live chain.
        { ["Blockchain:Mode=Live", "Blockchain:DefaultNetwork=Mainnet"], false, "real-value:mainnet" },
        // Mainnet enabled on any chain while executing live.
        { ["Blockchain:Mode=Live", "Blockchain:DefaultNetwork=Testnet", "Blockchain:Chains:0:ChainType=Algorand", "Blockchain:Chains:0:Mainnet:IsEnabled=true", "Blockchain:Chains:0:Mainnet:NodeUrl=https://mainnet.example.test"], false, "real-value:mainnet" },
        // A configured live commerce key arms the posture (presence only; the value is a placeholder).
        { ["Blockchain:Mode=Simulated", "Commerce:Stripe:Live:RestrictedKey=placeholder-not-a-real-credential"], false, "real-value:live-commerce" },
        // A mainnet section that is enabled but names no node cannot move value.
        { ["Blockchain:Mode=Live", "Blockchain:DefaultNetwork=Testnet", "Blockchain:Chains:0:ChainType=Algorand", "Blockchain:Chains:0:Mainnet:IsEnabled=true"], true, "test-network" },
        // Unparseable chain configuration fails closed.
        { ["Blockchain:Mode=Live", "Blockchain:DefaultNetwork=notanetwork"], false, "real-value:unreadable-configuration" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Posture_allows_only_a_non_real_value_node(string[] pairs, bool allowed, string label)
    {
        var configuration = Config(pairs.Select(pair => (pair[..pair.IndexOf('=')], pair[(pair.IndexOf('=') + 1)..])).ToArray());

        var decision = OperatorAttestationPosture.Evaluate(configuration);

        decision.Allowed.Should().Be(allowed);
        decision.Label.Should().Be(label);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("garbage", false)]
    [InlineData("true", true)]
    public void The_switch_is_off_unless_explicitly_true(string? value, bool expected)
    {
        var configuration = value is null
            ? Config()
            : Config((OperatorAttestationPosture.EnabledKey, value));

        OperatorAttestationPosture.IsEnabled(configuration).Should().Be(expected);
    }
}
