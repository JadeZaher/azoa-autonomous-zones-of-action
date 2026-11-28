using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Observability;

/// <summary>
/// Not ready until the KYC schema this build writes exists (migration 20261127_120000). A rolling deploy therefore never
/// routes traffic to this build on an older schema, where every AML write would fail. See Services/Kyc/AGENTS.md §deploy-order.
/// </summary>
public sealed class KycSchemaReadinessHealthCheck(ISurrealExecutor executor) : IHealthCheck
{
    /// <summary>Table -> fields/indexes this build requires.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Required = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["kyc_screening_result"] = ["sequence", "healed_out_of_order", "screening_source", "provider_reference", "provider_decision", "kyc_screening_result_lineage_sequence"],
        ["kyc_screening_monitor"] = ["screening_source", "reference_kind"],
        ["kyc_submission"] = ["suspended_at", "suspension_reason"],
        ["kyc_identity"] = ["recipe_two_person_key"],
    };

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var missing = new List<string>();
        try
        {
            foreach (var (table, names) in Required)
            {
                var info = await executor.ExecuteAsync(SurrealQuery.Of("INFO FOR TABLE $_table").WithParam("_table", table), cancellationToken);
                if (info.Count == 0 || !info[0].IsOk)
                    return HealthCheckResult.Unhealthy($"The KYC schema could not be inspected ({table}).");
                var definition = JsonSerializer.Serialize(info.GetValues<JsonElement>(0));
                missing.AddRange(names.Where(name => !definition.Contains($"\"{name}\"", StringComparison.Ordinal)).Select(name => $"{table}.{name}"));
            }
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Unhealthy("The KYC schema could not be inspected.", exception);
        }

        return missing.Count == 0
            ? HealthCheckResult.Healthy("KYC schema matches this build.")
            : HealthCheckResult.Unhealthy("KYC schema migration has not been applied: missing " + string.Join(", ", missing) + ".");
    }
}
