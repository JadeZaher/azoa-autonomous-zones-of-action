using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.IntegrationTests.Oidc;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.McpConnector;
using AZOA.WebAPI.Services.Oidc;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SurrealForge.Client.Query;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.McpConnector;

/// <summary>
/// The public MCP connector driven the way Claude and Claude Code drive it: discover from a 401, sign the member in through
/// OAuth (PKCE, RFC 8707 resource, a client ID metadata document), then talk Streamable HTTP with the official SDK client.
/// See Mcp/AGENTS.md and Services/McpConnector/AGENTS.md.
/// </summary>
public sealed class McpConnectorFlowTests : IntegrationTestBase, IDisposable
{
    private static readonly string[] ToolNames = ["whoami", "list_templates", "validate_workflow", "preview_workflow", "read_run", "list_my_workflows", "list_my_runs", "get_notification_channels", "publish_workflow", "run_workflow", "send_signal"];
    private static readonly string[] ReadTools = ["whoami", "list_templates", "validate_workflow", "preview_workflow", "read_run", "list_my_workflows", "list_my_runs", "get_notification_channels"];
    private static readonly string[] LegacyTools = ["action_reachability", "action_catalog", "action_author", "holon_traverse", "nft_ownership_graph", "user_scoped_query", "vector_search"];

    private readonly McpConnectorHost _host;

    public McpConnectorFlowTests(AZOATestWebApplicationFactory factory) : base(factory) => _host = new McpConnectorHost(factory);

    public void Dispose() => _host.Dispose();

    private Task<Guid> MemberAsync(string role = AzoaDappRoles.User) => SeedMemberAsync(_host.Services, role);

    private static async Task<Guid> SeedMemberAsync(IServiceProvider services, string role = AzoaDappRoles.User, bool active = true, Guid? owner = null)
    {
        var id = await OidcFlow.SeedUserAsync(services, ownerTenantId: owner);
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserStore>();
        var user = (await users.GetByIdAsync(id)).Result!;
        if (role != AzoaDappRoles.User) (await users.TryAssignDappRoleAsync(id, user.DappRole, role)).IsError.Should().BeFalse();
        if (!active) (await users.TrySetActiveAsync(id, true, false)).IsError.Should().BeFalse();
        return id;
    }

    private static string Text(CallToolResult result) => string.Join("", result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    private static JsonElement Json(CallToolResult result) => JsonDocument.Parse(Text(result)).RootElement.Clone();

    [Fact]
    public async Task A_client_discovers_signs_the_member_in_and_lists_tools_prompts_and_skills()
    {
        var protocol = _host.Protocol();

        // 1. Unauthenticated /mcp: 401 pointing at the protected-resource metadata.
        using (var challenge = await _host.RawMcpAsync(null))
        {
            challenge.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            challenge.Headers.WwwAuthenticate.ToString().Should().Contain($"resource_metadata=\"{McpConnectorHost.Issuer}/.well-known/oauth-protected-resource\"")
                .And.Contain("scope=\"mcp:read\"");
        }

        // 2. RFC 9728 then RFC 8414 metadata.
        var resource = await protocol.GetFromJsonAsync<JsonElement>(".well-known/oauth-protected-resource");
        resource.GetProperty("resource").GetString().Should().Be(McpConnectorHost.Resource);
        resource.GetProperty("authorization_servers")[0].GetString().Should().Be(McpConnectorHost.Issuer);
        resource.GetProperty("bearer_methods_supported").EnumerateArray().Select(e => e.GetString()).Should().Equal("header");
        var server = await protocol.GetFromJsonAsync<JsonElement>(".well-known/oauth-authorization-server");
        server.GetProperty("issuer").GetString().Should().Be(McpConnectorHost.Issuer);
        server.GetProperty("code_challenge_methods_supported").EnumerateArray().Select(e => e.GetString()).Should().Equal("S256");
        server.GetProperty("grant_types_supported").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo("authorization_code", "refresh_token");
        server.GetProperty("token_endpoint_auth_methods_supported").EnumerateArray().Select(e => e.GetString()).Should().Contain("none");
        server.GetProperty("client_id_metadata_document_supported").GetBoolean().Should().BeTrue();
        server.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString()).Should().Contain(["mcp:read", "offline_access"]);
        server.TryGetProperty("registration_endpoint", out _).Should().BeFalse("there is no open dynamic client registration");

        // 3. Authorize with PKCE + resource + a metadata-document client; the member sees the connector consent and approves.
        var member = await MemberAsync();
        var clientId = _host.PublishClient();
        var verifier = OidcFlow.NewVerifier();
        var parked = await _host.AuthorizeAsync(clientId, McpConnectorHost.ClaudeCallback, verifier, "mcp:read offline_access");
        parked.GetLeftPart(UriPartial.Path).Should().Be($"{McpConnectorHost.FrontendBaseUrl}/oidc/login");
        var requestId = OidcFlow.Param(parked, "request")!;
        var described = await protocol.GetFromJsonAsync<JsonElement>($"connect/authorize/{requestId}");
        described.GetProperty("clientDomain").GetString().Should().Be(new Uri(clientId).Host);
        described.GetProperty("connector").GetProperty("resource").GetString().Should().Be(McpConnectorHost.Resource);
        var context = await _host.Session(member).GetFromJsonAsync<JsonElement>($"connect/authorize/{requestId}/context");
        context.GetProperty("consentRequired").GetBoolean().Should().BeTrue();
        context.GetProperty("connectorScopes").EnumerateArray().Select(e => e.GetProperty("scope").GetString()).Should().Equal("mcp:read", "offline_access");
        using var complete = await _host.Session(member).PostAsJsonAsync($"connect/authorize/{requestId}/complete", new { consent = true });
        var redirect = new Uri((await complete.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("redirectUri").GetString()!);
        redirect.GetLeftPart(UriPartial.Path).Should().Be(McpConnectorHost.ClaudeCallback);
        OidcFlow.Param(redirect, "state").Should().Be("s1");
        OidcFlow.Param(redirect, "iss").Should().Be(McpConnectorHost.Issuer);

        // 4. Code for tokens: an mcp_access token for exactly this resource, plus a refresh token.
        var tokens = await _host.ExchangeAsync(clientId, OidcFlow.Param(redirect, "code")!, verifier);
        tokens.TryGetProperty("id_token", out _).Should().BeFalse();
        tokens.GetProperty("refresh_token").GetString().Should().NotBeNullOrEmpty();
        var access = tokens.GetProperty("access_token").GetString()!;
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(access);
        jwt.Audiences.Should().Equal(McpConnectorHost.Resource);
        jwt.Claims.Single(c => c.Type == "token_use").Value.Should().Be("mcp_access");
        jwt.Subject.Should().NotContain(member.ToString("N")).And.NotContain(member.ToString(), "the client sees a pairwise subject, never the internal account id");
        (jwt.ValidTo - jwt.IssuedAt).Should().BeCloseTo(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5));

        // 5. initialize + tools/list + whoami over Streamable HTTP with the official client.
        await using var client = await _host.McpClientAsync(access);
        client.ServerInstructions.Should().Contain("test network").And.Contain("azoa://skills/azoa-orient");
        var tools = await client.ListToolsAsync();
        tools.Select(tool => tool.Name).Should().BeEquivalentTo(ToolNames);
        tools.Select(tool => tool.Name).Should().NotContain(LegacyTools);
        foreach (var tool in tools)
        {
            tool.Name.Length.Should().BeLessThanOrEqualTo(64);
            tool.ProtocolTool.Annotations!.Title.Should().NotBeNullOrWhiteSpace();
            tool.ProtocolTool.Annotations.ReadOnlyHint.Should().Be(ReadTools.Contains(tool.Name), tool.Name);
            tool.ProtocolTool.Annotations.DestructiveHint.Should().Be(!ReadTools.Contains(tool.Name), tool.Name);
        }
        var whoami = Json(await client.CallToolAsync("whoami"));
        whoami.GetProperty("memberId").GetString().Should().Be(jwt.Subject);
        whoami.ToString().Should().NotContain(member.ToString()).And.NotContain(member.ToString("N")).And.NotContain("@person.test", "no internal id or email reaches a third-party tool");
        whoami.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo("mcp:read", "offline_access");
        whoami.GetProperty("client").GetProperty("host").GetString().Should().Be(new Uri(clientId).Host);
        whoami.TryGetProperty("untrusted_server_text", out _).Should().BeTrue();

        // Skills travel with the connector: prompts from devkit/plugin/prompts, skills as azoa://skills/<name> resources.
        var promptFiles = Directory.GetFiles(Path.Combine(RepoRoot(), "devkit", "plugin", "prompts"), "*.md");
        (await client.ListPromptsAsync()).Should().HaveCount(promptFiles.Length);
        var resources = await client.ListResourcesAsync();
        resources.Select(r => r.Uri).Should().Contain("azoa://skills/azoa-orient").And.OnlyContain(uri => uri.StartsWith("azoa://skills/"));
        var orient = await client.ReadResourceAsync("azoa://skills/azoa-orient");
        orient.Contents.OfType<TextResourceContents>().Single().Text.Should().Be(
            await File.ReadAllTextAsync(Path.Combine(RepoRoot(), "devkit", "plugin", "skills", "azoa-orient", "SKILL.md")));

        // No token, code or refresh token ever reaches the logs.
        var secrets = new[] { access, tokens.GetProperty("refresh_token").GetString()!, OidcFlow.Param(redirect, "code")! };
        _host.Log.Lines.Should().NotContain(line => secrets.Any(secret => line.Contains(secret)));
    }

    [Fact]
    public async Task A_refresh_rotates_and_replaying_the_old_one_ends_the_whole_connection()
    {
        var member = await MemberAsync();
        var clientId = _host.PublishClient();
        var verifier = OidcFlow.NewVerifier();
        var first = await _host.ExchangeAsync(clientId, await _host.CodeAsync(member, clientId, verifier, "mcp:read offline_access"), verifier);
        var firstRefresh = first.GetProperty("refresh_token").GetString()!;

        using var rotated = await _host.RefreshAsync(clientId, firstRefresh);
        rotated.StatusCode.Should().Be(HttpStatusCode.OK, await rotated.Content.ReadAsStringAsync());
        var second = await rotated.Content.ReadFromJsonAsync<JsonElement>();
        var secondRefresh = second.GetProperty("refresh_token").GetString()!;
        secondRefresh.Should().NotBe(firstRefresh);
        (await _host.RawMcpAsync(second.GetProperty("access_token").GetString())).StatusCode.Should().Be(HttpStatusCode.OK);

        // Replay of the spent token: invalid_grant, and the live pair dies with it.
        using var replay = await _host.RefreshAsync(clientId, firstRefresh);
        replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
        using var afterReplay = await _host.RefreshAsync(clientId, secondRefresh);
        (await afterReplay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
        (await _host.RawMcpAsync(second.GetProperty("access_token").GetString())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // A refresh token is bound to its client.
        var other = await _host.ConnectAsync(member, "mcp:read offline_access");
        using var stolen = await _host.RefreshAsync(_host.PublishClient(), other.GetProperty("refresh_token").GetString()!);
        (await stolen.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Disconnecting_or_signing_out_everywhere_ends_refresh_and_access()
    {
        var member = await MemberAsync();
        var tokens = await _host.ConnectAsync(member, "mcp:read offline_access");
        var connections = await _host.Session(member).GetFromJsonAsync<JsonElement>("connect/account/connectors");
        var grantId = connections.EnumerateArray().Single().GetProperty("grantId").GetString()!;

        (await _host.Session(Guid.NewGuid()).DeleteAsync($"connect/account/connectors/{grantId}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "only the member can disconnect");
        (await _host.Session(member).DeleteAsync($"connect/account/connectors/{grantId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await _host.RawMcpAsync(tokens.GetProperty("access_token").GetString())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var clientId = JwtClientId(tokens.GetProperty("access_token").GetString()!);
        using var refresh = await _host.RefreshAsync(clientId, tokens.GetProperty("refresh_token").GetString()!);
        (await refresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
        (await _host.Session(member).GetFromJsonAsync<JsonElement>("connect/account/connectors")).GetArrayLength().Should().Be(0);

        // Sign out everywhere moves the member's watermark: every connector grant made before it stops.
        var again = await _host.ConnectAsync(member, "mcp:read offline_access");
        await Task.Delay(TimeSpan.FromSeconds(2.1));
        (await _host.Session(member).PostAsync("api/user/logout", null)).IsSuccessStatusCode.Should().BeTrue();
        (await _host.RawMcpAsync(again.GetProperty("access_token").GetString())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var afterLogout = await _host.RefreshAsync(JwtClientId(again.GetProperty("access_token").GetString()!), again.GetProperty("refresh_token").GetString()!);
        (await afterLogout.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Only_an_mcp_access_token_for_this_resource_opens_mcp()
    {
        var member = await MemberAsync();

        // A login JWT (HS256), an API key and a relying-party OIDC access token are all refused.
        (await _host.RawMcpAsync(OidcRealBearerFactory.MintJwt(member, DateTimeOffset.UtcNow))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _host.RawMcpAsync(null, request => request.Headers.Add("X-Api-Key", "azoa_" + new string('a', 64)))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var rp = await OidcFlow.SeedClientAsync(_host.Services);
        var rpVerifier = OidcFlow.NewVerifier();
        var (rpCode, _) = await OidcFlow.CodeAsync(_host.Protocol(), _host.Session(member), rp, rpVerifier);
        var rpTokens = await OidcFlow.TokensAsync(_host.Protocol(), rp, rpCode, rpVerifier);
        (await _host.RawMcpAsync(rpTokens.GetProperty("access_token").GetString())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // An mcp_access token signed by this node for another audience is refused too.
        var good = await _host.ConnectAsync(member);
        var foreign = await MintAsync(new JwtSecurityTokenHandler().ReadJwtToken(good.GetProperty("access_token").GetString()!), "https://other.example.test/mcp");
        (await _host.RawMcpAsync(foreign)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _host.RawMcpAsync(good.GetProperty("access_token").GetString())).StatusCode.Should().Be(HttpStatusCode.OK);

        // A relying-party code exchanged with a resource gets no token (RFC 8707: no passthrough to another audience).
        var (code2, _) = await OidcFlow.CodeAsync(_host.Protocol(), _host.Session(member), rp, rpVerifier);
        using var withResource = await _host.TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code2, ["redirect_uri"] = OidcFlow.RedirectUri,
            ["client_id"] = rp, ["code_verifier"] = rpVerifier, ["resource"] = McpConnectorHost.Resource,
        });
        (await withResource.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_target");
    }

    [Fact]
    public async Task An_mcp_access_token_is_refused_on_api_routes()
    {
        using var realBearer = new McpConnectorHost(Factory, realBearer: true);
        var member = await SeedMemberAsync(realBearer.Services);
        var access = (await realBearer.ConnectAsync(member)).GetProperty("access_token").GetString()!;

        var api = realBearer.Server.CreateClient();
        api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        (await api.GetAsync($"api/action/runs/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await api.GetAsync($"api/user/{member}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await realBearer.RawMcpAsync(access)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Authorize_refuses_a_missing_resource_and_redirects_the_client_did_not_declare()
    {
        var clientId = _host.PublishClient(McpConnectorHost.ClaudeCallback, "http://127.0.0.1/callback");
        var verifier = OidcFlow.NewVerifier();

        var noResource = await _host.AuthorizeAsync(clientId, McpConnectorHost.ClaudeCallback, verifier, "mcp:read", resource: null);
        noResource.GetLeftPart(UriPartial.Path).Should().Be(McpConnectorHost.ClaudeCallback);
        OidcFlow.Param(noResource, "error").Should().Be("invalid_target");
        OidcFlow.Param(noResource, "code").Should().BeNull();

        var otherResource = await _host.AuthorizeAsync(clientId, McpConnectorHost.ClaudeCallback, verifier, "mcp:read", resource: "https://other.example.test/mcp");
        OidcFlow.Param(otherResource, "error").Should().Be("invalid_target");

        var undeclared = await _host.AuthorizeAsync(clientId, "https://evil.example.test/cb", verifier, "mcp:read");
        undeclared.ToString().Should().StartWith($"{McpConnectorHost.FrontendBaseUrl}/oidc/error");
        OidcFlow.Param(undeclared, "code").Should().Be("bad_redirect_uri");

        // Loopback (Claude Code, desktop clients): any port matches; the path must not change.
        var member = await MemberAsync();
        var loopback = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}/callback";
        var code = await _host.CodeAsync(member, clientId, verifier, redirectUri: loopback);
        (await _host.ExchangeAsync(clientId, code, verifier, loopback)).GetProperty("access_token").GetString().Should().NotBeNullOrEmpty();
        var otherPath = await _host.AuthorizeAsync(clientId, "http://127.0.0.1:5555/elsewhere", verifier, "mcp:read");
        OidcFlow.Param(otherPath, "code").Should().Be("bad_redirect_uri");
    }

    public static TheoryData<string, string> RefusedDocuments() => new()
    {
        { "private address", "https://10.0.0.5/oauth/client.json" },
        { "metadata address", "https://169.254.169.254/oauth/client.json" },
        { "redirect", "redirect" },
        { "oversize", "oversize" },
        { "client_id mismatch", "mismatch" },
        { "not json", "html" },
    };

    [Theory]
    [MemberData(nameof(RefusedDocuments))]
    public async Task A_client_metadata_document_that_breaks_the_rules_is_refused(string _, string variant)
    {
        var clientId = variant.StartsWith("https://", StringComparison.Ordinal) ? variant : $"https://c{Guid.NewGuid():N}.example.test/oauth/client.json";
        var valid = new { client_id = clientId, client_name = "Example", redirect_uris = new[] { McpConnectorHost.ClaudeCallback } };
        switch (variant)
        {
            case "redirect":
                _host.Documents.Answer(clientId, () => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://elsewhere.example.test/c.json") } });
                break;
            case "oversize":
                _host.Documents.Serve(clientId, JsonSerializer.Serialize(new { valid.client_id, valid.client_name, valid.redirect_uris, padding = new string('x', 70_000) }));
                break;
            case "mismatch":
                _host.Documents.Serve(clientId, JsonSerializer.Serialize(new { client_id = "https://someone-else.example.test/c.json", valid.client_name, valid.redirect_uris }));
                break;
            case "html":
                _host.Documents.Serve(clientId, JsonSerializer.Serialize(valid), "text/html");
                break;
            default:
                _host.Documents.Serve(clientId, JsonSerializer.Serialize(valid));
                break;
        }

        var answer = await _host.AuthorizeAsync(clientId, McpConnectorHost.ClaudeCallback, OidcFlow.NewVerifier(), "mcp:read");

        answer.ToString().Should().StartWith($"{McpConnectorHost.FrontendBaseUrl}/oidc/error");
        OidcFlow.Param(answer, "code").Should().Be("unknown_client");
        if (variant.StartsWith("https://", StringComparison.Ordinal))
            _host.Documents.Requested.Should().NotContain(clientId, "a non-public address is refused before any connection");
    }

    [Fact]
    public async Task An_inactive_member_or_a_shell_account_gets_no_code()
    {
        var clientId = _host.PublishClient();
        foreach (var member in new[]
                 {
                     await SeedMemberAsync(_host.Services, active: false),
                     await SeedMemberAsync(_host.Services, owner: Guid.NewGuid()),
                 })
        {
            var parked = await _host.AuthorizeAsync(clientId, McpConnectorHost.ClaudeCallback, OidcFlow.NewVerifier(), "mcp:read");
            using var complete = await _host.Session(member).PostAsJsonAsync($"connect/authorize/{OidcFlow.Param(parked, "request")}/complete", new { consent = true });
            complete.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await complete.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("access_denied");
        }
    }

    [Fact]
    public async Task Each_tool_needs_its_scope_and_execute_needs_the_tick_and_a_test_network()
    {
        // A read-only grant cannot publish, run or signal.
        var reader = await MemberAsync();
        await using (var client = await _host.McpClientAsync((await _host.ConnectAsync(reader, "mcp:read dapp:develop action:execute")).GetProperty("access_token").GetString()!))
        {
            (await client.CallToolAsync("whoami")).IsError.Should().NotBe(true);
            foreach (var (tool, args) in new (string, Dictionary<string, object?>)[]
                     {
                         ("publish_workflow", new() { ["actionId"] = Guid.NewGuid(), ["agreed"] = true }),
                         ("run_workflow", new() { ["actionId"] = Guid.NewGuid(), ["previewHash"] = "x", ["agreed"] = true }),
                         ("send_signal", new() { ["runId"] = Guid.NewGuid(), ["gateId"] = "g", ["agreed"] = true }),
                     })
            {
                var refused = await client.CallToolAsync(tool, args);
                refused.IsError.Should().BeTrue(tool);
                Text(refused).Should().Contain("was not granted", tool);
            }
        }

        // Execute is granted only when ticked; then it is refused once the node stops being a test network.
        var runner = await MemberAsync();
        var ticked = await _host.ConnectAsync(runner, "mcp:read action:execute", grantExecute: true);
        ticked.GetProperty("scope").GetString()!.Split(' ').Should().Contain("action:execute");
        var configuration = (IConfigurationRoot)_host.Services.GetRequiredService<IConfiguration>();
        configuration["Blockchain:Bridge:RealValueEnabled"] = "true";
        try
        {
            await using var client = await _host.McpClientAsync(ticked.GetProperty("access_token").GetString()!);
            var refused = await client.CallToolAsync("run_workflow", new Dictionary<string, object?> { ["actionId"] = Guid.NewGuid(), ["previewHash"] = "x", ["agreed"] = true });
            refused.IsError.Should().BeTrue();
            Text(refused).Should().Contain("action:execute", "the scope is dropped as soon as the node stops being a test network");

            var verifier = OidcFlow.NewVerifier();
            var clientId = _host.PublishClient();
            var parked = await _host.AuthorizeAsync(clientId, McpConnectorHost.ClaudeCallback, verifier, "mcp:read action:execute");
            var context = await _host.Session(runner).GetFromJsonAsync<JsonElement>($"connect/authorize/{OidcFlow.Param(parked, "request")}/context");
            var execute = context.GetProperty("connectorScopes").EnumerateArray().Single(e => e.GetProperty("scope").GetString() == "action:execute");
            execute.GetProperty("available").GetBoolean().Should().BeFalse();
        }
        finally
        {
            configuration["Blockchain:Bridge:RealValueEnabled"] = "false";
        }
    }

    [Fact]
    public async Task A_write_needs_the_members_confirmation_and_leaves_one_audit_row_per_call()
    {
        var developer = await MemberAsync(AzoaDappRoles.Developer);
        var tokens = await _host.ConnectAsync(developer, "mcp:read dapp:develop");
        tokens.GetProperty("scope").GetString()!.Split(' ').Should().Contain("dapp:develop");
        await using var client = await _host.McpClientAsync(tokens.GetProperty("access_token").GetString()!);
        var template = Json(await client.CallToolAsync("list_templates", new Dictionary<string, object?> { ["id"] = "invoice-and-payment" }));
        var body = template.GetProperty("createPayload");

        var validated = Json(await client.CallToolAsync("validate_workflow", new Dictionary<string, object?> { ["body"] = body }));
        validated.GetProperty("valid").GetBoolean().Should().BeTrue(validated.ToString());

        // This client cannot elicit (stateless transport): without agreed, nothing is published.
        var refused = await client.CallToolAsync("publish_workflow", new Dictionary<string, object?> { ["body"] = body });
        refused.IsError.Should().BeTrue();
        Text(refused).Should().Contain("has not agreed");

        var published = Json(await client.CallToolAsync("publish_workflow", new Dictionary<string, object?> { ["body"] = body, ["agreed"] = true }));
        published.GetProperty("published").GetBoolean().Should().BeTrue(published.ToString());
        published.GetProperty("confirmedBy").GetString().Should().Be("assistant");
        published.GetProperty("confirmationNote").GetString().Should().Contain("assistant");

        var preview = Json(await client.CallToolAsync("preview_workflow", new Dictionary<string, object?> { ["actionId"] = published.GetProperty("actionId").GetGuid() }));
        preview.GetProperty("previewHash").GetString().Should().Be(published.GetProperty("publishedVersionHash").GetString());

        using var scope = _host.Services.CreateScope();
        var audit = await scope.ServiceProvider.GetRequiredService<ISurrealExecutor>().QueryAsync<McpToolAudit>(
            SurrealQuery<McpToolAudit>.From().Where(row => row.UserId == developer.ToString("N")));
        audit.Select(row => (row.Tool, row.Outcome)).Should().BeEquivalentTo(new[] { ("publish_workflow", "refused"), ("publish_workflow", "ok") });
        audit.Should().OnlyContain(row => row.ClientId.StartsWith("https://") && row.GrantId.Length > 0);
        audit.Single(row => row.Outcome == "ok").Target.Should().Be(published.GetProperty("actionId").GetGuid().ToString());
    }

    private async Task<string> MintAsync(JwtSecurityToken template, string audience)
    {
        using var scope = _host.Services.CreateScope();
        var credentials = await scope.ServiceProvider.GetRequiredService<IOidcSigningKeyService>().GetActiveSigningCredentialsAsync(IOidcSigningKeyService.PurposeOidc, default);
        var payload = new JwtPayload();
        foreach (var claim in template.Payload) payload[claim.Key] = claim.Value;
        payload["aud"] = audience;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(credentials) { ["typ"] = "at+jwt" }, payload));
    }

    private static string JwtClientId(string accessToken)
        => new JwtSecurityTokenHandler().ReadJwtToken(accessToken).Claims.Single(c => c.Type == McpClaims.ClientId).Value;

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AZOA.WebAPI.csproj"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
