using AZOA.WebAPI.Services.Posture;

namespace AZOA.WebAPI.Services.OperatorAttestation;

/// <summary>The node's real-value posture as seen by the attestation tool; <see cref="Label"/> is audited.</summary>
public sealed record OperatorAttestationPostureDecision(bool Allowed, string Label);

/// <summary>
/// Decides whether the node is in a non-real-value posture. See <c>Services/OperatorAttestation/AGENTS.md</c> §posture.
/// Delegates to <see cref="RealValuePosture.Evaluate"/>; the one remaining leniency (an enabled mainnet section with no
/// node URL) is documented in <c>Services/Posture/AGENTS.md</c>.
/// </summary>
public static class OperatorAttestationPosture
{
    public const string EnabledKey = "Kyc:OperatorAttestation:Enabled";
    public const string DefaultLifetimeDaysKey = "Kyc:OperatorAttestation:DefaultLifetimeDays";
    public const string MaxLifetimeDaysKey = "Kyc:OperatorAttestation:MaxLifetimeDays";
    public const string SimulatedLabel = RealValuePosture.SimulatedLabel;
    public const string TestNetworkLabel = RealValuePosture.TestNetworkLabel;

    /// <summary>True only on an explicit <c>true</c>; absent or unparseable reads as off.</summary>
    public static bool IsEnabled(IConfiguration configuration)
        => bool.TryParse(configuration[EnabledKey], out var enabled) && enabled;

    /// <summary>Evaluates the posture from live configuration; any unreadable configuration is not allowed.</summary>
    public static OperatorAttestationPostureDecision Evaluate(IConfiguration configuration)
    {
        var posture = RealValuePosture.Evaluate(configuration);
        var attestation = posture with
        {
            Armed = posture.Armed.Where(signal => signal != RealValuePosture.MainnetEnabledWithoutNode).ToArray()
        };
        return new OperatorAttestationPostureDecision(!attestation.RealValue, attestation.Label);
    }
}
