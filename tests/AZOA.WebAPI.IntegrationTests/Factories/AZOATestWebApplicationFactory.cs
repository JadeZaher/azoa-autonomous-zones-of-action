using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Persistence.Surreal;
using AZOA.WebAPI.Services.Auth;

namespace AZOA.WebAPI.IntegrationTests.Factories;

/// <summary>Isolated real-SurrealDB host with test authentication; see the integration directory's AGENTS.md.</summary>
public class AZOATestWebApplicationFactory : WebApplicationFactory<Program>
{
    /// <summary>
    /// SurrealDB namespace the in-process app writes to for this factory.
    ///
    /// One factory exists per test class (IClassFixture), so this value gives
    /// per-class isolation: classes run in parallel under their own namespace,
    /// methods within a class share it and run serially. The value is a
    /// server-safe Guid-hex identifier (no hyphens) generated once per factory.
    ///
    /// IntegrationTestBase reads this so the namespace it CREATES + applies the
    /// generated schema to is the SAME namespace the app CONNECTS to. Before
    /// this was wired the factory left SurrealDb:Namespace at its "azoa" default
    /// while the harness created a different per-test guid namespace — every
    /// controller write then faulted with "The namespace 'azoa' does not exist".
    /// </summary>
    public string TestNamespace { get; } = $"itest{Guid.NewGuid():N}";

    /// <summary>Database the app + harness agree on (created by IntegrationTestBase).</summary>
    public const string TestDatabase = "test";

    /// <summary>Forwarding policy scheme (test-only) that routes X-Api-Key requests to
    /// the real ApiKey handler and everything else to TestAuthHandler.</summary>
    private const string TestAuthForwardScheme = "TestAuthForward";

    /// <summary>
    /// One wallet-encryption key per test PROCESS, random, in memory only. Independent
    /// hosts (ArdanovaSimulatedFactory, the MCP auth factory) share a namespace with
    /// this factory's host, so rows encrypted by one must decrypt in the other.
    /// </summary>
    public static string TestWalletEncryptionKey { get; } =
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));

    /// <summary>Creates the isolated namespace before application hosted services start.</summary>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        SurrealTestSchema.BootstrapHostedServicePrerequisitesAsync(TestNamespace)
            .GetAwaiter()
            .GetResult();
        return base.CreateHost(builder);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("IntegrationTest");
        builder.UseSetting("OpenTelemetry:ExportEnabled", "false");
        // Anonymous seeding (api/user/register) spends one address's "financial" bucket, 10 per 60 s by default; keep the limiter
        // in the pipeline but give a class's setup more permits than its pace can spend, like the other derived hosts here.
        builder.UseSetting("RateLimiting:Financial:PermitLimit", "500");

        // ── Surreal connection settings must land in HOST configuration ──────
        // SurrealForge 1.0.0's AddSurrealForgeSdk takes a concrete options
        // instance, because it has to know the endpoint and the auth scope at
        // *registration* time (to pick the transport, the auth strategy and the
        // name of the HttpClient the SDK will resolve). Program.cs therefore
        // binds the section eagerly, while it is still executing its top-level
        // statements -- which is BEFORE any ConfigureAppConfiguration delegate
        // this factory registers has run. Values supplied only through
        // ConfigureAppConfiguration below arrive too late and the app silently
        // falls back to SurrealConnectionOptions' own default endpoint
        // (http://localhost:8442), where nothing is listening.
        //
        // UseSetting writes into the web host's configuration, which
        // WebApplicationBuilder.Configuration already contains when Program.cs
        // runs, so these are the values the eager bind actually sees. They are
        // duplicated into the in-memory collection below so anything that reads
        // the section late sees the same thing.
        foreach (var (key, value) in SurrealHostSettings())
            builder.UseSetting(key, value);

        builder.ConfigureAppConfiguration((_, config) =>
        {
            // Minimal JWT config so the JWT middleware initialises without
            // throwing; the TestAuthHandler takes over auth in the test pipeline.
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"]      = "super-secret-test-key-that-is-long-enough!",
                ["Jwt:Issuer"]   = "test",
                ["Jwt:Audience"] = "test",
                ["OpenTelemetry:ExportEnabled"] = "false",

                // Keep the AZOA provider key so Program.cs provider-selection code
                // (if any) doesn't throw on missing config.
                ["AZOA:DefaultProvider"] = "SurrealDb",

                // WalletKeyService refuses an empty key at construction, and the
                // ValueRailStartup boot guard constructs it in every host; see
                // TestWalletEncryptionKey for why every test host shares one key.
                ["AZOA:WalletEncryptionKey"] = TestWalletEncryptionKey,

                // Treasury routing validates the requested Simulated provider while this host stays
                // Live: serve the simulated rail (AGENTS.md §treasury-provider-config). Late source on
                // purpose, so derived hosts that arm real value boot and get the use-time refusal.
                ["Blockchain:SimulatedRail:Enabled"] = "true"
            });

            // Same keys as UseSetting above; see the note there.
            config.AddInMemoryCollection(SurrealHostSettings());
        });

        builder.ConfigureTestServices(services =>
        {
            // Add the test-only handler alongside the REAL schemes registered in
            // Program.cs (JWT, ApiKey, MultiScheme). Re-calling AddAuthentication
            // reconfigures the options delegate without clearing the existing
            // SchemeMap, so ApiKeyAuthenticationHandler survives and can be exercised.
            //
            // user-dapp-rbac AC3 (keystone): the default scheme is a FORWARDING
            // policy scheme so an X-Api-Key request routes to the REAL
            // ApiKeyAuthenticationHandler (which re-reads the owner's CURRENT DappRole),
            // while every other request routes to TestAuthHandler (the JWT-equivalent
            // fake). This is what lets the stale-scope revocation test hit real auth
            // enforcement instead of the always-manager test principal.
            services.AddAuthentication(options =>
            {
                options.DefaultScheme             = TestAuthForwardScheme;
                options.DefaultAuthenticateScheme = TestAuthForwardScheme;
                options.DefaultChallengeScheme    = TestAuthForwardScheme;
            })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                TestAuthHandler.SchemeName, _ => { })
            .AddPolicyScheme(TestAuthForwardScheme, TestAuthForwardScheme, options =>
            {
                options.ForwardDefaultSelector = context =>
                    context.Request.Headers.ContainsKey("X-Api-Key")
                        ? ApiKeyAuthenticationHandler.SchemeName
                        : TestAuthHandler.SchemeName;
            });

            // Production first-party policies intentionally select Bearer. In this
            // test host only, forward that scheme to the synthetic login principal.
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                options.ForwardAuthenticate = TestAuthHandler.SchemeName;
                options.ForwardChallenge = TestAuthHandler.SchemeName;
            });

        });
    }

    /// <summary>
    /// SurrealDB connection settings for the test host. The options class
    /// properties are Endpoint / User / Password -- the ":Username" key on an
    /// early baseline did NOT bind, so requests hit Surreal anonymously and were
    /// rejected with -32002 permission errors.
    ///
    /// Namespace/database are pinned to this factory's per-class test scope so
    /// the app writes to the SAME namespace IntegrationTestBase creates and
    /// schemas; without them the app falls back to the "azoa" default that no
    /// test ever creates ("The namespace 'azoa' does not exist" on every write).
    /// </summary>
    private Dictionary<string, string?> SurrealHostSettings() => new()
    {
        ["SurrealDb:Endpoint"]  = SurrealTestDefaults.Endpoint,
        ["SurrealDb:User"]      = SurrealTestDefaults.User,
        ["SurrealDb:Password"]  = SurrealTestDefaults.Password,
        ["SurrealDb:Namespace"] = TestNamespace,
        ["SurrealDb:Database"]  = TestDatabase,
        ["SurrealDb:AuthenticationScope"] = "Root",
        ["SurrealRuntime:Endpoint"] = SurrealTestDefaults.Endpoint,
        ["SurrealRuntime:User"] = SurrealTestDefaults.User,
        ["SurrealRuntime:Password"] = SurrealTestDefaults.Password,
        ["SurrealRuntime:Namespace"] = TestNamespace,
        ["SurrealRuntime:Database"] = TestDatabase,
        ["SurrealRuntime:AuthenticationScope"] = "Root",
    };

    /// <summary>Stores a DApp role on an existing user, as an operator's assignment would. API-key creation reads the stored role, not the token's.</summary>
    public async Task GrantStoredRoleAsync(Guid userId, string role)
    {
        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Interfaces.Stores.IUserStore>();
        var current = await users.GetByIdAsync(userId);
        if (current.IsError || current.Result is null)
            throw new InvalidOperationException($"User {userId} does not exist: {current.Message}");
        var assigned = await users.TryAssignDappRoleAsync(userId, current.Result.DappRole, role);
        if (assigned.IsError)
            throw new InvalidOperationException($"Could not store role {role}: {assigned.Message}");
    }

    /// Create an HTTP client pre-configured with the test-auth header.
    public HttpClient CreateAuthenticatedClient(string? dappRole = AzoaDappRoles.Manager)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        if (!string.IsNullOrWhiteSpace(dappRole))
            client.DefaultRequestHeaders.Add(TestAuthHandler.DappRoleHeaderName, dappRole);
        return client;
    }

    /// <summary>
    /// Create an HTTP client authenticated as a specific user id. Used by
    /// IDOR / multi-tenant integration tests that need to act as User A in
    /// one request and User B in the next.
    /// </summary>
    public HttpClient CreateAuthenticatedClientForUser(Guid userId, string? dappRole = AzoaDappRoles.Manager)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.ToString());
        if (!string.IsNullOrWhiteSpace(dappRole))
            client.DefaultRequestHeaders.Add(TestAuthHandler.DappRoleHeaderName, dappRole);
        return client;
    }

    /// <summary>
    /// user-dapp-rbac: an operator-authenticated client (JWT-equivalent scheme with
    /// operator:admin + role=Admin stamped). Defaults to the canonical node operator
    /// identity; callers may supply a user id for policy-only coverage.
    /// </summary>
    public HttpClient CreateOperatorClient(Guid? userId = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        client.DefaultRequestHeaders.Add(
            TestAuthHandler.UserHeaderName,
            (userId ?? AZOA.WebAPI.Services.Admin.NodeOperatorIdentity.UserId).ToString());
        return client;
    }

    public HttpClient CreateOperatorOnlyClient(Guid? userId = null)
    {
        var client = CreateOperatorClient(userId);
        client.DefaultRequestHeaders.Add(TestAuthHandler.OperatorOnlyHeaderName, "true");
        return client;
    }

    public HttpClient CreateNodeGovernClient(Guid? userId = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.NodeGovernHeaderName, "true");
        if (userId.HasValue)
            client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.Value.ToString());
        return client;
    }

    /// <summary>
    /// user-dapp-rbac AC3 (keystone): an HTTP client that authenticates via the REAL
    /// ApiKeyAuthenticationHandler using a genuinely-minted raw key (X-Api-Key header, no
    /// X-Test-Auth). The forwarding policy scheme routes it to the real handler, which
    /// re-reads the owner user's CURRENT DappRole — so a key minted while the owner was
    /// a developer is correctly denied after the owner is demoted.
    /// </summary>
    public HttpClient CreateApiKeyClient(string rawKey)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", rawKey);
        return client;
    }
}
