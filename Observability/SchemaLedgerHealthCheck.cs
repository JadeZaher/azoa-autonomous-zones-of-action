using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Observability;

/// <summary>
/// Degraded when the schema job has not applied every schema/migration file this build ships (compared with
/// SurrealForge's <c>schema_migration</c> ledger by name + SHA-256). See Persistence/SurrealDb/AGENTS.md §schema-health.
/// </summary>
public sealed class SchemaLedgerHealthCheck(ISurrealExecutor executor, IHostEnvironment environment) : IHealthCheck
{
    private const int ListedLimit = 8;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var root = LocateSchemaRoot(environment.ContentRootPath, AppContext.BaseDirectory);
        if (root is null)
            return HealthCheckResult.Degraded("Schema files are not packaged with this build; the schema version cannot be compared.");

        Dictionary<string, string> recorded;
        try
        {
            var response = await executor.ExecuteAsync(SurrealQuery.Of("SELECT file_name, checksum FROM schema_migration"), cancellationToken);
            if (response.Count == 0 || !response[0].IsOk)
                return HealthCheckResult.Degraded("The schema ledger could not be read.");
            recorded = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in response.GetValues<JsonElement>(0))
            {
                if (row.TryGetProperty("file_name", out var name) && row.TryGetProperty("checksum", out var checksum))
                    recorded[name.GetString() ?? ""] = checksum.GetString() ?? "";
            }
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Degraded("The schema ledger could not be read.", exception);
        }

        var behind = Compare(ExpectedChecksums(root), recorded);
        if (behind.Count == 0)
            return HealthCheckResult.Healthy("Database schema matches this build.");
        var listed = string.Join(", ", behind.Take(ListedLimit)) + (behind.Count > ListedLimit ? $" and {behind.Count - ListedLimit} more" : "");
        return HealthCheckResult.Degraded($"Database schema is behind this build ({behind.Count} file(s)): {listed}. Check the azoa-schema job (runbooks/schema-job-failed.md).");
    }

    /// <summary>Files this build expects but the ledger lacks ("not applied") or recorded with other bytes ("differs").</summary>
    public static IReadOnlyList<string> Compare(IReadOnlyDictionary<string, string> expected, IReadOnlyDictionary<string, string> recorded) =>
        expected
            .Where(pair => !recorded.TryGetValue(pair.Key, out var checksum) || !string.Equals(checksum, pair.Value, StringComparison.OrdinalIgnoreCase))
            .Select(pair => recorded.ContainsKey(pair.Key) ? $"{pair.Key} (differs)" : $"{pair.Key} (not applied)")
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToList();

    /// <summary>What the schema job applies: Generated/Schemas overlaid by CompatibilityBaselines, plus Migrations.</summary>
    public static IReadOnlyDictionary<string, string> ExpectedChecksums(string schemaRoot)
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var directory in new[] { Path.Combine("Generated", "Schemas"), "CompatibilityBaselines", "Migrations" })
        {
            var path = Path.Combine(schemaRoot, directory);
            if (!Directory.Exists(path)) continue;
            foreach (var file in Directory.EnumerateFiles(path, "*.surql"))
                expected[Path.GetFileName(file)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
        }
        return expected;
    }

    /// <summary>The container copies Persistence/SurrealDb to /app/persistence/SurrealDb; a repo checkout keeps the original case.</summary>
    public static string? LocateSchemaRoot(params string[] bases) =>
        bases
            .SelectMany(basePath => new[] { Path.Combine(basePath, "persistence", "SurrealDb"), Path.Combine(basePath, "Persistence", "SurrealDb") })
            .FirstOrDefault(candidate => Directory.Exists(Path.Combine(candidate, "Generated", "Schemas")));
}
