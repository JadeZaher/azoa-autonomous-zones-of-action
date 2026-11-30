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
using SurrealForge.Client;
using SurrealForge.Client.Connection;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Tests.Commerce.Credentials;

/// <summary>One SurrealDB namespace with the committed binding golden, a multi-account fake Stripe and the seam as registered by AddCommerceCredentials.</summary>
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
        var schema = await File.ReadAllTextAsync(Path.Combine(SchemaDirectory(), CommerceCredentialBinding.SchemaNameConst + ".surql"));
        await Post(_sql, "DEFINE DATABASE IF NOT EXISTS test; USE DB test;\n" + schema);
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
    public async Task<string> AddBindingAsync(string subProduct, string mode, string account, string state, string environment = "test", bool compromised = false)
    {
        var key = Guid.NewGuid().ToString("N");
        var statement = $"CREATE type::record('commerce_credential_binding', '{key}') CONTENT {{ sub_product_id: '{subProduct}', environment: '{environment}', mode: '{mode}', stripe_account_id: '{account}', state: '{state}', compromised: {(compromised ? "true" : "false")}, hash: 'h', created_at: time::now(), updated_at: time::now() }}";
        var response = await _sql!.PostAsync("/sql", new StringContent(statement, Encoding.UTF8, "text/plain"));
        var body = await response.Content.ReadAsStringAsync();
        if (body.Contains("\"status\":\"ERR\"")) throw new InvalidOperationException("Binding insert refused: " + body);
        return key;
    }

    /// <summary>The seam as the join slice will register it, over this harness's database and Stripe.</summary>
    public ServiceProvider Services(IDictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = FakeStripeHandler.BaseUrl,
            ["Commerce:Stripe:test:RestrictedKey"] = BrokerKey,
            ["Commerce:Stripe:test:BrokerAccountId"] = BrokerAccount,
        };
        foreach (var (name, value) in overrides ?? new Dictionary<string, string?>()) settings[name] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddCommerceCredentials(configuration, runHealthWorker: false);
        services.AddSingleton<IHttpClientFactory>(Stripe);
        services.AddSingleton<ICommerceKeySource>(OwnKeys);
        services.AddScoped(_ => Executor!);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static HttpClient Client(string? ns)
    {
        var http = new HttpClient { BaseAddress = new Uri(CommerceSurrealFixture.Endpoint), Timeout = TimeSpan.FromSeconds(20) };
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

/// <summary>Test-only own-keys key source: the Phase 3b plug point, filled from a map instead of encrypted rows.</summary>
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
/// Several fake Stripe accounts: <c>GET /v1/account</c> answers the account that owns the bearer key (401 for unknown keys);
/// everything else goes to the shared <see cref="FakeStripeHandler"/>. Records which key each request carried.
/// </summary>
public sealed class MultiAccountStripe : DelegatingHandler, IHttpClientFactory
{
    public MultiAccountStripe() : base(new FakeStripeHandler()) { }

    public ConcurrentDictionary<string, string> AccountByKey { get; } = new();

    public ConcurrentQueue<(string Path, string Key)> Requests { get; } = new();

    public int AccountProbes => Requests.Count(request => request.Path == "/v1/account");

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var key = request.Headers.Authorization?.Parameter ?? string.Empty;
        Requests.Enqueue((request.RequestUri!.AbsolutePath, key));
        if (request.RequestUri.AbsolutePath != "/v1/account") return await base.SendAsync(request, cancellationToken);
        return AccountByKey.TryGetValue(key, out var account)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"id\":\"{account}\",\"object\":\"account\"}}", Encoding.UTF8, "application/json") }
            : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{\"error\":{\"type\":\"invalid_request_error\"}}") };
    }
}
