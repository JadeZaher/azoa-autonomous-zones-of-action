// SPDX-License-Identifier: UNLICENSED
// Real-SurrealDB harness for rail coexistence tests; see tests/AZOA.WebAPI.Tests/Commerce/Coexistence/AGENTS.md.

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using SurrealForge.Client;
using SurrealForge.Client.Connection;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Tests.Commerce.Coexistence;

/// <summary>Skips when no SurrealDB answers, unless AZOA_REQUIRE_REAL_SURREAL=1 (then it fails).</summary>
public sealed class CoexistenceFactAttribute : FactAttribute
{
    public CoexistenceFactAttribute()
    {
        if (CoexistenceSurrealFixture.Reachable || Environment.GetEnvironmentVariable("AZOA_REQUIRE_REAL_SURREAL") == "1") return;
        Skip = $"SurrealDB not reachable at {CoexistenceSurrealFixture.Endpoint}";
    }
}

/// <summary>One namespace holding the commerce goldens plus the unit rail's reversal and lot tables, applied as the deploy does.</summary>
public sealed class CoexistenceSurrealFixture : IAsyncLifetime
{
    public static readonly string Endpoint =
        Environment.GetEnvironmentVariable("AZOA_TEST_SURREAL_ENDPOINT") is { Length: > 0 } custom ? custom.Trim() : "http://127.0.0.1:8020";

    public static readonly bool Reachable = Probe();

    private readonly string _namespace = $"coexist{Guid.NewGuid():N}";
    private HttpClient? _http;

    public ISurrealExecutor Executor { get; private set; } = null!;

    public static string NewId() => Guid.NewGuid().ToString("N");

    public async Task InitializeAsync()
    {
        if (!Reachable) return;
        using (var root = Client(null)) await Post(root, $"DEFINE NAMESPACE IF NOT EXISTS {_namespace}");
        _http = Client(_namespace);
        var batch = new StringBuilder("DEFINE DATABASE IF NOT EXISTS test; USE DB test;\n");
        foreach (var table in Tables())
            batch.AppendLine(await File.ReadAllTextAsync(Path.Combine(SchemaDirectory(), table + ".surql"))).AppendLine(";");
        await Post(_http, batch.ToString());
        _http.DefaultRequestHeaders.Add("Surreal-DB", "test");

        Executor = ExecutorFor(Endpoint);
    }

    public async Task DisposeAsync()
    {
        _http?.Dispose();
        if (!Reachable) return;
        using var root = Client(null);
        try { await Post(root, $"REMOVE NAMESPACE IF EXISTS {_namespace}"); } catch (HttpRequestException) { }
    }

    /// <summary>An executor on this fixture's namespace; a dead endpoint gives one whose every read throws.</summary>
    public ISurrealExecutor ExecutorFor(string endpoint) => new DefaultSurrealExecutor(new SurrealDbNetConnection(new SurrealConnectionOptions
    {
        Endpoint = endpoint, Namespace = _namespace, Database = "test", User = "root", Password = "root",
    }));

    /// <summary>Runs one statement; returns whether the database accepted it and its raw result.</summary>
    public async Task<(bool Accepted, JsonElement Result)> RunAsync(string surql)
    {
        var response = await _http!.PostAsync("/sql", new StringContent(surql, Encoding.UTF8, "text/plain"));
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var last = document.RootElement.EnumerateArray().Last().Clone();
        return (last.GetProperty("status").GetString() == "OK", last.GetProperty("result"));
    }

    public async Task<bool> CreateAsync(string table, string id, string content) =>
        (await RunAsync($"CREATE type::record('{table}', '{id}') CONTENT {content}")).Accepted;

    public async Task<long> CountAsync(string table) =>
        (await RunAsync($"RETURN array::len((SELECT id FROM {table}))")).Result.GetInt64();

    /// <summary>Every row of a table as JSON text, for before/after comparison.</summary>
    public async Task<string> DumpAsync(string table) =>
        (await RunAsync($"SELECT * FROM {table} ORDER BY id")).Result.GetRawText();

    private static IEnumerable<string> Tables() => typeof(CommerceCredentialBinding).Assembly.GetTypes()
        .Where(type => type.Namespace == typeof(CommerceCredentialBinding).Namespace)
        .Select(type => type.GetCustomAttributes(false).OfType<SurrealForge.Client.Schema.SurrealTableAttribute>().FirstOrDefault()?.Name)
        .OfType<string>().Concat(["fiat_reversal", "on_ramp_lot"]).OrderBy(name => name, StringComparer.Ordinal);

    private static HttpClient Client(string? ns)
    {
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }, disposeHandler: true) { BaseAddress = new Uri(Endpoint), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("root:root"u8));
        if (ns is not null) http.DefaultRequestHeaders.Add("Surreal-NS", ns);
        return http;
    }

    private static async Task Post(HttpClient http, string surql)
    {
        var response = await http.PostAsync("/sql", new StringContent(surql, Encoding.UTF8, "text/plain"));
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode || body.Contains("\"status\":\"ERR\"")) throw new InvalidOperationException("Schema apply failed: " + body);
    }

    private static bool Probe()
    {
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }, disposeHandler: true) { BaseAddress = new Uri(Endpoint), Timeout = TimeSpan.FromSeconds(2) };
            return http.GetAsync("/health").GetAwaiter().GetResult().IsSuccessStatusCode;
        }
        catch (Exception) { return false; }
    }

    private static string SchemaDirectory()
    {
        for (var dir = AppContext.BaseDirectory; dir is not null; dir = Directory.GetParent(dir)?.FullName)
        {
            var candidate = Path.Combine(dir, "Persistence", "SurrealDb", "Generated", "Schemas");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException("Persistence/SurrealDb/Generated/Schemas not found above " + AppContext.BaseDirectory);
    }
}
