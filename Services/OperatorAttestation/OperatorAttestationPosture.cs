using AZOA.WebAPI.Core;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Services.Commerce.Credentials;

namespace AZOA.WebAPI.Services.OperatorAttestation;

/// <summary>The node's real-value posture as seen by the attestation tool; <see cref="Label"/> is audited.</summary>
public sealed record OperatorAttestationPostureDecision(bool Allowed, string Label);

/// <summary>
/// Decides whether the node is in a non-real-value posture. See <c>Services/OperatorAttestation/AGENTS.md</c> §posture.
/// Allowed only when nothing real is armed AND (chain execution is simulated OR the default network is a test network).
/// </summary>
public static class OperatorAttestationPosture
{
    public const string EnabledKey = "Kyc:OperatorAttestation:Enabled";
    public const string DefaultLifetimeDaysKey = "Kyc:OperatorAttestation:DefaultLifetimeDays";
    public const string MaxLifetimeDaysKey = "Kyc:OperatorAttestation:MaxLifetimeDays";
    private const string LiveCommerceKeyPath =
        $"{CommerceStripeNodeOptions.SectionName}:Live:{nameof(CommerceStripeEnvironmentSlots.RestrictedKey)}";
    public const string SimulatedLabel = "simulated";
    public const string TestNetworkLabel = "test-network";

    /// <summary>True only on an explicit <c>true</c>; absent or unparseable reads as off.</summary>
    public static bool IsEnabled(IConfiguration configuration)
        => bool.TryParse(configuration[EnabledKey], out var enabled) && enabled;

    /// <summary>Evaluates the posture from live configuration; any unreadable configuration is not allowed.</summary>
    public static OperatorAttestationPostureDecision Evaluate(IConfiguration configuration)
    {
        try
        {
            var armed = new List<string>();
            if (configuration.GetValue<bool>("Blockchain:Bridge:RealValueEnabled"))
                armed.Add("real-value-bridging");
            if (configuration.GetValue<bool>("Fiat:Enabled")
                && string.Equals(configuration["Fiat:Environment"]?.Trim(), "live", StringComparison.OrdinalIgnoreCase))
                armed.Add("live-fiat");

            // Presence only: the key value is never read into a variable or logged.
            if (!string.IsNullOrWhiteSpace(configuration[LiveCommerceKeyPath]))
                armed.Add("live-commerce");

            var chain = configuration.GetSection("Blockchain").Get<BlockchainConfig>() ?? new BlockchainConfig();
            var simulated = BlockchainProviderFactory.IsSimulated(chain);
            if (!simulated)
            {
                if (chain.DefaultNetwork == ChainNetwork.Mainnet || chain.Chains.Any(item => item.Mainnet is { IsEnabled: true, NodeUrl.Length: > 0 }))
                    armed.Add("mainnet");
                else if (chain.DefaultNetwork is not (ChainNetwork.Devnet or ChainNetwork.Testnet))
                    armed.Add("unknown-network");
            }

            return armed.Count > 0
                ? new OperatorAttestationPostureDecision(false, "real-value:" + string.Join(",", armed))
                : new OperatorAttestationPostureDecision(true, simulated ? SimulatedLabel : TestNetworkLabel);
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException)
        {
            return new OperatorAttestationPostureDecision(false, "real-value:unreadable-configuration");
        }
    }
}
