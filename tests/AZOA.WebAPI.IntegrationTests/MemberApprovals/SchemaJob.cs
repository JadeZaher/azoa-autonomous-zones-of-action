using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SurrealForge.Schema.Migration;

namespace AZOA.WebAPI.IntegrationTests.MemberApprovals;

/// <summary>
/// The deploy path's migration engine (<c>SurrealForge.Schema.Migration.MigrationRunner</c>, the code <c>surrealforge up</c> runs):
/// checksum ledger, per-file apply, statement errors fail the file. Lets a migration test run exactly what the schema job runs
/// instead of posting the file through the app's own lenient helper. See Persistence/SurrealDb/AGENTS.md §deploy-path.
/// </summary>
public sealed class SchemaJob(string endpoint, string ns, string db) : ISurrealConnection
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }, disposeHandler: true)
    {
        BaseAddress = new Uri(endpoint)
    };

    /// <summary>Applies every file in <paramref name="migrationsDir"/> not yet in the ledger; returns how many were applied.</summary>
    public async Task<int> UpAsync(string migrationsDir, CancellationToken ct = default)
    {
        var runner = new MigrationRunner(this, "integration-test", ns, db);
        var plan = await runner.ApplyAsync(MigrationRunner.DiscoverFiles(migrationsDir), false, false, ct);
        return plan.Count(item => item.Action == MigrationAction.Apply);
    }

    public Task<SurrealExecutionResult> ExecuteAsync(string surql, CancellationToken ct) => SendAsync(surql, scoped: true, ct);

    public Task<SurrealExecutionResult> ExecuteUnscopedAsync(string surql, CancellationToken ct) => SendAsync(surql, scoped: false, ct);

    private async Task<SurrealExecutionResult> SendAsync(string surql, bool scoped, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/sql") { Content = new StringContent(surql, Encoding.UTF8, "text/plain") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("root:root")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (scoped)
        {
            request.Headers.Add("Surreal-NS", ns);
            request.Headers.Add("Surreal-DB", db);
        }
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(body);
        var failed = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray().FirstOrDefault(item => item.GetProperty("status").GetString() != "OK")
            : default;
        return failed.ValueKind == JsonValueKind.Undefined
            ? new SurrealExecutionResult("OK", null, body)
            : new SurrealExecutionResult(failed.GetProperty("status").GetString() ?? "ERR", failed.GetProperty("result").ToString(), body);
    }
}
