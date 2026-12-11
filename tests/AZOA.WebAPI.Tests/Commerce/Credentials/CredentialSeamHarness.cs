// SPDX-License-Identifier: UNLICENSED
// Real SurrealDB + fake Stripe harness for the credential seam; see tests/AZOA.WebAPI.Tests/Commerce/Credentials/AGENTS.md.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Tests.Commerce.Persistence;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SurrealForge.Client;
using SurrealForge.Client.Connection;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Tests.Commerce.Credentials;

/// <summary>One SurrealDB namespace with the committed commerce goldens, a multi-account fake Stripe and the seam as registered by AddCommerceCredentials.</summary>
public sealed class CredentialSeamHarness : IAsyncLifetime
{
    public const string BrokerAccount = "acct_escherbridge_test";
    public const string BrokerKey = "rk_test_broker_SENTINEL_0001";
    public const string PartnerAccount = "acct_partner_two";
    public const string PartnerKey = "rk_test_partner_SENTINEL_0002";

    private readonly string _namespace = $"credseam{Guid.NewGuid():N}";
    private HttpClient? _sql;

    public MultiAccountStripe Stripe { get; } = new();

    public TestOwnKeysSource OwnKeys { get; } = new();

    public ISurrealExecutor? Executor { get; private set; }

    public async Task InitializeAsync()
    {
        if (!CommerceSurrealFixture.Reachable) return;
        using (var root = Client(null)) await Post(root, $"DEFINE NAMESPACE IF NOT EXISTS {_namespace}");
        _sql = Client(_namespace);
        var batch = new StringBuilder("DEFINE DATABASE IF NOT EXISTS test; USE DB test;\n");
        foreach (var table in CommerceTables())
            batch.AppendLine(await File.ReadAllTextAsync(Path.Combine(SchemaDirectory(), table + ".surql"))).AppendLine(";");
        await Post(_sql, batch.ToString());
        _sql.DefaultRequestHeaders.Add("Surreal-DB", "test");
        Executor = new DefaultSurrealExecutor(new SurrealDbNetConnection(new SurrealConnectionOptions
        {
            Endpoint = CommerceSurrealFixture.Endpoint, Namespace = _namespace, Database = "test", User = "root", Password = "root",
        }));
        Stripe.AccountByKey[BrokerKey] = BrokerAccount;
        Stripe.AccountByKey[PartnerKey] = PartnerAccount;
    }

    public async Task DisposeAsync()
    {
        _sql?.Dispose();
        if (!CommerceSurrealFixture.Reachable) return;
        using var root = Client(null);
        try { await Post(root, $"REMOVE NAMESPACE IF EXISTS {_namespace}"); } catch (HttpRequestException) { }
    }

    /// <summary>Writes a binding row exactly as the schema accepts it; returns its key.</summary>
    public Task<string> AddBindingAsync(string subProduct, string mode, string account, string state, string environment = "test",
        bool compromised = false, string? keyRefs = null) =>
        CreateAsync("commerce_credential_binding",
            $"{{ sub_product_id: '{subProduct}', environment: '{environment}', mode: '{mode}', stripe_account_id: '{account}', state: '{state}', compromised: {(compromised ? "true" : "false")}, {(keyRefs is null ? "" : $"key_refs: {keyRefs}, ")}hash: 'h', created_at: time::now(), updated_at: time::now() }}");

    /// <summary>Writes an order row under a binding (a tail's parent); returns its key.</summary>
    public Task<string> AddOrderAsync(string bindingKey, string subProduct, string environment = "test") =>
        CreateAsync("commerce_order",
            $"{{ sub_product_id: '{subProduct}', environment: '{environment}', binding_id: type::record('commerce_credential_binding', '{bindingKey}'), request_key: '{Guid.NewGuid():N}', request_hash: 'h', policy_version: 1, total_minor: 100, created_at: time::now() }}");

    /// <summary>The seam as the join slice will register it, over this harness's database, Stripe and <paramref name="clock"/>.</summary>
    public ServiceProvider Services(IDictionary<string, string?>? overrides = null, TimeProvider? clock = null, ILoggerProvider? logs = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = FakeStripeHandler.BaseUrl,
            ["Commerce:Stripe:test:RestrictedKey"] = BrokerKey,
            ["Commerce:Stripe:test:BrokerAccountId"] = BrokerAccount,
        };
        foreach (var (name, value) in overrides ?? new Dictionary<string, string?>()) settings[name] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddLogging(builder => { if (logs is not null) builder.AddProvider(logs); });
        if (clock is not null) services.AddSingleton(clock);
        services.AddSingleton(new CommerceStripeTestOverrides { AllowNonStripeApiBaseUrl = true });
        services.AddCommerceCredentials(configuration, runHealthWorker: false);
        services.UseCommerceKeySource(OwnKeys);
        services.AddSingleton<IHttpClientFactory>(Stripe);
        services.AddScoped(_ => Executor!);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task<string> CreateAsync(string table, string content)
    {
        var key = Guid.NewGuid().ToString("N");
        var response = await _sql!.PostAsync("/sql", new StringContent($"CREATE type::record('{table}', '{key}') CONTENT {content}", Encoding.UTF8, "text/plain"));
        var body = await response.Content.ReadAsStringAsync();
        if (body.Contains("\"status\":\"ERR\"")) throw new InvalidOperationException($"{table} insert refused: " + body);
        return key;
    }

    private static IEnumerable<string> CommerceTables() => typeof(CommerceCredentialBinding).Assembly.GetTypes()
        .Where(type => type.Namespace == typeof(CommerceCredentialBinding).Namespace)
        .Select(type => type.GetCustomAttributes(false).OfType<SurrealForge.Client.Schema.SurrealTableAttribute>().FirstOrDefault()?.Name)
        .OfType<string>().OrderBy(name => name, StringComparer.Ordinal);

    private static HttpClient Client(string? ns)
    {
        var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }, disposeHandler: true) { BaseAddress = new Uri(CommerceSurrealFixture.Endpoint), Timeout = TimeSpan.FromSeconds(20) };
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

    private static string SchemaDirectory()
    {
        for (var dir = AppContext.BaseDirectory; dir is not null; dir = Directory.GetParent(dir)?.FullName)
        {
            var candidate = Path.Combine(dir, "Persistence", "SurrealDb", "Generated", "Schemas");
            if (Directory.Exists(candidate)) return candidate;
        }

        throw new DirectoryNotFoundException("Persistence/SurrealDb/Generated/Schemas not found.");
    }
}

/// <summary>Test own-keys key source, installed through <c>UseCommerceKeySource</c> (the Phase 3b plug point), filled from a map.</summary>
public sealed class TestOwnKeysSource : ICommerceKeySource
{
    public ConcurrentDictionary<string, string> KeyByBinding { get; } = new();

    public string Mode => CommerceModes.OwnKeys;

    public CommerceKeyLookup MoneyKeyFor(CommerceCredentialBinding binding) =>
        KeyByBinding.TryGetValue(CommerceBindingId.KeyOf(binding.Id)!, out var key)
            ? CommerceKeyLookup.Of(key)
            : CommerceKeyLookup.Refused(CommerceCredentialRefusalCode.KeyNotConfigured, "No test key for this binding.");
}

/// <summary>
/// Several fake Stripe accounts: <c>GET /v1/account</c> answers the account that owns the bearer key, 403 with Stripe's
/// permission message for keys in <see cref="KeysLackingAccountRead"/>, 401 for unknown keys; everything else goes to the
/// shared <see cref="FakeStripeHandler"/>. Records which key each request carried.
/// </summary>
public sealed class MultiAccountStripe : DelegatingHandler, IHttpClientFactory
{
    public MultiAccountStripe() : base(new FakeStripeHandler()) { }

    public ConcurrentDictionary<string, string> AccountByKey { get; } = new();

    public ConcurrentDictionary<string, bool> KeysLackingAccountRead { get; } = new();

    public ConcurrentQueue<(string Path, string Key)> Requests { get; } = new();

    public int AccountProbes => Requests.Count(request => request.Path == "/v1/account");

    public int ProbesWith(string key) => Requests.Count(request => request.Path == "/v1/account" && request.Key == key);

    /// <summary>Delay before answering <c>GET /v1/account</c>, so concurrent probes overlap.</summary>
    public TimeSpan ProbeDelay { get; set; }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = request.Headers.Authorization?.Parameter ?? string.Empty;
        Requests.Enqueue((request.RequestUri!.AbsolutePath, key));
        if (request.RequestUri.AbsolutePath != "/v1/account") return await base.SendAsync(request, cancellationToken);
        if (ProbeDelay > TimeSpan.Zero) await Task.Delay(ProbeDelay, cancellationToken);
        if (KeysLackingAccountRead.ContainsKey(key))
            return new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"The provided key does not have the required permissions for this endpoint.\"}}"),
            };
        return AccountByKey.TryGetValue(key, out var account)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"id\":\"{account}\",\"object\":\"account\"}}", Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"Invalid API Key provided\"}}") };
    }
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Collects log lines for assertions on what reached the log sink.</summary>
public sealed class CapturedLogs : ILoggerProvider
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Sink(this);

    public void Dispose() { }

    private sealed class Sink(CapturedLogs owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue((logLevel, formatter(state, exception)));
    }
}
