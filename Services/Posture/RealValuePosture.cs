using AZOA.WebAPI.Core;
using AZOA.WebAPI.Services.Commerce.Credentials;

namespace AZOA.WebAPI.Services.Posture;

/// <summary>The node's real-value posture: every armed signal, or none. See <c>Services/Posture/AGENTS.md</c>.</summary>
public sealed record RealValuePostureDecision(bool Simulated, IReadOnlyList<string> Armed)
{
    /// <summary>True when any real-value signal is armed.</summary>
    public bool RealValue => Armed.Count > 0;

    /// <summary>Audited label: <c>simulated</c>, <c>test-network</c>, or <c>real-value:&lt;signals&gt;</c>.</summary>
    public string Label => RealValue ? "real-value:" + string.Join(",", Armed)
        : Simulated ? RealValuePosture.SimulatedLabel : RealValuePosture.TestNetworkLabel;
}

/// <summary>The single, strictest real-value evaluator; the simulated rail, readiness and attestation all read it.</summary>
public static class RealValuePosture
{
    public const string SimulatedLabel = "simulated";
    public const string TestNetworkLabel = "test-network";

    public const string RealValueBridging = "real-value-bridging";
    public const string LiveFiat = "live-fiat";
    public const string LiveCommerce = "live-commerce";
    /// <summary>Mainnet is the default network, or a mainnet endpoint with a node URL is enabled.</summary>
    public const string Mainnet = "mainnet";
    /// <summary>A mainnet section is enabled but names no node URL. Still armed: the URL is one setting away.</summary>
    public const string MainnetEnabledWithoutNode = "mainnet-enabled";
    public const string UnknownNetwork = "unknown-network";
    public const string UnreadableConfiguration = "unreadable-configuration";

    /// <summary>Every signal <see cref="Evaluate"/> can report, so tests enumerate the same list.</summary>
    public static readonly IReadOnlyList<string> Signals =
        [RealValueBridging, LiveFiat, LiveCommerce, Mainnet, MainnetEnabledWithoutNode, UnknownNetwork, UnreadableConfiguration];

    private const string LiveCommerceKeyPath =
        $"{CommerceStripeNodeOptions.SectionName}:Live:{nameof(CommerceStripeEnvironmentSlots.RestrictedKey)}";

    /// <summary>The mainnet rule: an enabled mainnet section is armed, whatever its URL. Simulated entries never bind mainnet.</summary>
    public static bool IsMainnetEnabled(BlockchainChainConfig chain)
        => chain.Mainnet.IsEnabled && !string.Equals(chain.ChainType?.Trim(), "Simulated", StringComparison.OrdinalIgnoreCase);

    /// <summary>Evaluates live configuration; unreadable configuration is armed (fail closed).</summary>
    public static RealValuePostureDecision Evaluate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        try
        {
            var armed = new List<string>();
            if (configuration.GetValue<bool>("Blockchain:Bridge:RealValueEnabled"))
                armed.Add(RealValueBridging);
            if (configuration.GetValue<bool>("Fiat:Enabled")
                && string.Equals(configuration["Fiat:Environment"]?.Trim(), "live", StringComparison.OrdinalIgnoreCase))
                armed.Add(LiveFiat);
            // Presence only: the key value is never read into a variable or logged.
            if (!string.IsNullOrWhiteSpace(configuration[LiveCommerceKeyPath]))
                armed.Add(LiveCommerce);

            var chain = configuration.GetSection("Blockchain").Get<BlockchainConfig>() ?? new BlockchainConfig();
            var simulated = string.Equals(chain.Mode?.Trim(), "Simulated", StringComparison.OrdinalIgnoreCase);
            if (!simulated)
            {
                if (chain.DefaultNetwork == ChainNetwork.Mainnet
                    || chain.Chains.Any(item => IsMainnetEnabled(item) && item.Mainnet.NodeUrl.Length > 0))
                    armed.Add(Mainnet);
                else if (chain.DefaultNetwork is not (ChainNetwork.Devnet or ChainNetwork.Testnet))
                    armed.Add(UnknownNetwork);
                if (!armed.Contains(Mainnet) && chain.Chains.Any(IsMainnetEnabled))
                    armed.Add(MainnetEnabledWithoutNode);
            }
            return new RealValuePostureDecision(simulated, armed);
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException)
        {
            return new RealValuePostureDecision(false, [UnreadableConfiguration]);
        }
    }
}
