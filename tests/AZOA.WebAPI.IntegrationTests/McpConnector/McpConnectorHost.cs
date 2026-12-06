using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.IntegrationTests.Http.Infrastructure;
using AZOA.WebAPI.IntegrationTests.Oidc;
using AZOA.WebAPI.Services.McpConnector;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace AZOA.WebAPI.IntegrationTests.McpConnector;

/// <summary>
/// One connector-enabled host over the class fixture's namespace. The only fake is the HTTP edge a client-metadata document is
/// fetched from (<see cref="Documents"/>); everything else is the real host, auth, stores and SurrealDB.
/// </summary>
public sealed class McpConnectorHost : IDisposable
{
    public const string Issuer = "https://issuer.azoa.test";
    public const string Resource = Issuer + "/mcp";
    public const string FrontendBaseUrl = "https://app.azoa.test";
    public const string ClaudeCallback = "https://claude.ai/api/mcp/auth_callback";

    public WebApplicationFactory<Program> Server { get; }
    public FakeDocumentHost Documents { get; } = new();
    public ServerLog Log { get; } = new(LogLevel.Trace);

    private readonly bool _realBearer;

    public McpConnectorHost(AZOATestWebApplicationFactory factory, bool realBearer = false, params (string Key, string Value)[] settings)
        : this(factory, null, realBearer, settings) { }

    /// <summary>As above, plus test service overrides (e.g. a stepped <see cref="TimeProvider"/>).</summary>
    public McpConnectorHost(AZOATestWebApplicationFactory factory, Action<IServiceCollection>? configureServices, bool realBearer = false,
        params (string Key, string Value)[] settings)
    {
        _realBearer = realBearer;
        Server = factory.WithWebHostBuilder(host =>
        {
            host.UseSetting("Oidc:Issuer", Issuer);
            host.UseSetting("Oidc:FrontendBaseUrl", FrontendBaseUrl);
            host.UseSetting("Oidc:PairwiseSecret", Convert.ToBase64String(Enumerable.Range(7, 48).Select(i => (byte)i).ToArray()));
            host.UseSetting("McpConnector:Enabled", "true");
            host.UseSetting("McpConnector:ResourceUrl", Resource);
            host.UseSetting("McpConnector:RequestsPerMinute", "10000");
            host.UseSetting("RateLimiting:Financial:PermitLimit", "100000");
            foreach (var (key, value) in settings) host.UseSetting(key, value);
            host.ConfigureLogging(logging => logging.AddProvider(Log).AddFilter<ServerLog>(null, LogLevel.Trace));
            host.ConfigureTestServices(services =>
            {
                services.AddHttpClient(McpClientMetadataFetcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Documents);
                configureServices?.Invoke(services);
                if (!realBearer) return;
                // The production JWT bearer pipeline (OnTokenValidated included) instead of the synthetic test principal.
                services.AddAuthentication(o =>
                {
                    o.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
                    o.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                    o.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                });
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
                {
                    o.ForwardAuthenticate = null;
                    o.ForwardChallenge = null;
                });
            });
        });
    }

    public IServiceProvider Services => Server.Services;

    /// <summary>A browser or OAuth client: anonymous, never follows redirects.</summary>
    public HttpClient Protocol() => Server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>The frontend holding the member's AZOA login session.</summary>
    public HttpClient Session(Guid userId)
    {
        var client = Server.CreateClient();
        if (_realBearer)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OidcRealBearerFactory.MintJwt(userId, DateTimeOffset.UtcNow));
            return client;
        }
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.ToString());
        return client;
    }

    /// <summary>Publishes a client ID metadata document at a fresh host and returns its client_id.</summary>
    public string PublishClient(params string[] redirectUris)
    {
        var clientId = $"https://c{Guid.NewGuid():N}.example.test/oauth/client.json";
        Documents.Serve(clientId, JsonSerializer.Serialize(new
        {
            client_id = clientId,
            client_name = "Example Agent",
            redirect_uris = redirectUris.Length == 0 ? [ClaudeCallback] : redirectUris,
            token_endpoint_auth_method = "none",
        }));
        return clientId;
    }

    /// <summary>GET connect/authorize as an MCP client would; returns the 302 target.</summary>
    public async Task<Uri> AuthorizeAsync(string clientId, string redirectUri, string verifier, string scope, string? resource = Resource, string state = "s1")
    {
        var query = $"client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code"
            + $"&scope={Uri.EscapeDataString(scope)}&state={state}&code_challenge={OidcFlow.Challenge(verifier)}&code_challenge_method=S256"
            + (resource is null ? string.Empty : $"&resource={Uri.EscapeDataString(resource)}");
        using var response = await Protocol().GetAsync("connect/authorize?" + query);
        if (response.StatusCode != HttpStatusCode.Redirect) throw new InvalidOperationException($"authorize answered {(int)response.StatusCode}");
        return response.Headers.Location!;
    }

    /// <summary>The whole consent leg: authorize, the member signs in and approves, the client gets its code.</summary>
    public async Task<string> CodeAsync(Guid userId, string clientId, string verifier, string scope = "mcp:read",
        string redirectUri = ClaudeCallback, bool grantExecute = false)
    {
        var parked = await AuthorizeAsync(clientId, redirectUri, verifier, scope);
        var requestId = OidcFlow.Param(parked, "request") ?? throw new InvalidOperationException($"no request in {parked}");
        using var complete = await Session(userId).PostAsJsonAsync($"connect/authorize/{requestId}/complete", new { consent = true, grantExecute });
        var body = await complete.Content.ReadAsStringAsync();
        if (!complete.IsSuccessStatusCode) throw new InvalidOperationException($"complete answered {(int)complete.StatusCode}: {body}");
        var redirect = new Uri(JsonDocument.Parse(body).RootElement.GetProperty("redirectUri").GetString()!);
        return OidcFlow.Param(redirect, "code")!;
    }

    public Task<HttpResponseMessage> TokenAsync(IDictionary<string, string> form)
        => Protocol().PostAsync("connect/token", new FormUrlEncodedContent(form));

    public async Task<JsonElement> ExchangeAsync(string clientId, string code, string verifier, string redirectUri = ClaudeCallback)
    {
        using var response = await TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri,
            ["client_id"] = clientId, ["code_verifier"] = verifier, ["resource"] = Resource,
        });
        var body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException($"token answered {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Signs a member in through the full client flow and returns the token response.</summary>
    public async Task<JsonElement> ConnectAsync(Guid userId, string scope = "mcp:read", bool grantExecute = false)
    {
        var clientId = PublishClient();
        var verifier = OidcFlow.NewVerifier();
        return await ExchangeAsync(clientId, await CodeAsync(userId, clientId, verifier, scope, grantExecute: grantExecute), verifier);
    }

    public Task<HttpResponseMessage> RefreshAsync(string clientId, string refreshToken)
        => TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = clientId, ["resource"] = Resource,
        });

    /// <summary>A POST to /mcp carrying only the given Authorization header (or none).</summary>
    public async Task<HttpResponseMessage> RawMcpAsync(string? bearer, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        configure?.Invoke(request);
        return await Protocol().SendAsync(request);
    }

    /// <summary>The official SDK client over Streamable HTTP, authenticated with <paramref name="accessToken"/>.</summary>
    public async Task<McpClient> McpClientAsync(string accessToken)
    {
        var http = Server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
        }, http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    public void Dispose() => Server.Dispose();
}

/// <summary>The HTTP edge a client-metadata document lives at: canned answers per URL, everything else 404.</summary>
public sealed class FakeDocumentHost : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Func<HttpResponseMessage>> _answers = new(StringComparer.Ordinal);
    public ConcurrentBag<string> Requested { get; } = [];

    public void Serve(string url, string json, string contentType = "application/json")
        => Answer(url, () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, contentType) });

    public void Answer(string url, Func<HttpResponseMessage> answer) => _answers[url] = answer;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        Requested.Add(url);
        return Task.FromResult(_answers.TryGetValue(url, out var answer) ? answer() : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
