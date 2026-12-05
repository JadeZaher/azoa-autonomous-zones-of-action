using System.Diagnostics;
using System.Globalization;
using AZOA.WebAPI.Providers.Blockchain;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AZOA.WebAPI.Observability;

/// <summary>Reports the simulated rail: off, served (posture ok), or switched on but refused by the posture gate.</summary>
public sealed class SimulatedRailHealthCheck(IConfiguration configuration) : IHealthCheck
{
    private static readonly string LedgerSince =
        Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var decision = SimulatedRail.Evaluate(configuration);
        var result = (decision.Enabled, decision.Available) switch
        {
            (false, _) => HealthCheckResult.Healthy("Simulated rail disabled."),
            (true, true) => HealthCheckResult.Healthy(
                $"Simulated rail enabled; posture {decision.Posture}; in-memory ledger since {LedgerSince} (resets on restart)."),
            _ => HealthCheckResult.Degraded(
                $"Simulated rail switched on but refused: {decision.RefusalCode} (posture {decision.Posture})."),
        };
        return Task.FromResult(result);
    }
}
