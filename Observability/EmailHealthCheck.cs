using AZOA.WebAPI.Services.Auth;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace AZOA.WebAPI.Observability;

/// <summary>Reports the configured mail provider; deliberately not a live send.</summary>
public sealed class EmailHealthCheck(EmailOptions options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        => Task.FromResult(HealthCheckResult.Healthy(options.SendsMail
            ? $"Mail provider: {options.Provider} (configured, not probed)."
            : "Mail provider: stub (no external mail is sent)."));
}
