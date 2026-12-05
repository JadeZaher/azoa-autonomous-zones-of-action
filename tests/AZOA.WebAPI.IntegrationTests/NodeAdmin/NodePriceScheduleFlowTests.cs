using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.NodeAdmin;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using SurrealForge.Client;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.IntegrationTests.NodeAdmin;

/// <summary>Real-auth host with the legacy reserved operator seeded and the tables the price schedule and reserve reads touch.</summary>
public sealed class NodePriceScheduleFactory : NodeAdminWebApplicationFactory
{
    public const string OperatorUsername = "price-operator";
    public static readonly string OperatorPassword = "Op-" + Convert.ToHexString(Guid.NewGuid().ToByteArray()) + "x9";

    protected override IEnumerable<string> ExtraTables => ["tenant_price_schedule", "platform_token", "platform_reserve_ledger"];

    protected override IEnumerable<KeyValuePair<string, string>> ExtraSettings =>
    [
        new("NodeOperator:Username", OperatorUsername),
        new("NodeOperator:Password", OperatorPassword),
        new("NodeOperator:CredentialRevision", "1"),
    ];
}

/// <summary>
/// The node-wide price schedule and the operator reads of reserve partitions and checkout capability, through the production auth
/// pipeline. The bug these pin: the tenant routes carry a bare <c>[Authorize]</c>, which the node-operator token gate refuses, so no
/// operator or node admin could register or read the price and no card purchase could ever be credited.
/// </summary>
public sealed class NodePriceScheduleFlowTests(NodePriceScheduleFactory factory)
    : NodeAdminHttpTestBase(factory), IClassFixture<NodePriceScheduleFactory>
{
    private const string NodePrice = "/api/operator/fiat/price-schedule";
    private const string TenantPrice = "/api/fiat/price-schedule";
    private const string Asset = "Algorand/1001";
    private const string Partitions = "/api/admin/platform-token/partitions";
    private const string Capabilities = "/api/operator/fiat/checkout-capabilities";

    private static object Registration(string rate = "100", long? expectedCurrentVersion = null, bool retire = false, string assetId = "1001") => new
    {
        chainType = "Algorand", assetId, unitsPerMinorUnit = rate, source = "operator-quote", note = "1 ARDA = $0.01",
        expectedCurrentVersion, retire,
    };

    [Fact]
    public async Task The_legacy_operator_registers_the_node_price_reads_it_back_and_can_correct_and_retire_it()
    {
        var legacy = await LegacyLoginAsync();

        (await SendToAsync(HttpMethod.Get, $"{NodePrice}/{Asset}", token: legacy)).Status
            .Should().Be(HttpStatusCode.NotFound, "nothing registered yet; the legacy operator is admitted, not refused at the token gate");

        var registered = await SendToAsync(HttpMethod.Post, NodePrice, Registration(), legacy);
        registered.Status.Should().Be(HttpStatusCode.OK, registered.Body.ToString());
        registered.Result.GetProperty("version").GetInt64().Should().Be(1);
        registered.Result.GetProperty("unitsPerMinorUnit").GetString().Should().Be("100");
        registered.Result.GetProperty("status").GetString().Should().Be("Active");
        registered.Result.GetProperty("note").GetString().Should().Be("1 ARDA = $0.01 [by legacy-operator]", "the row itself names its actor");

        var current = await SendToAsync(HttpMethod.Get, $"{NodePrice}/{Asset}", token: legacy);
        current.Status.Should().Be(HttpStatusCode.OK);
        current.Result.GetProperty("unitsPerMinorUnit").GetString().Should().Be("100");

        // A stale quote of the current version is refused; the right one appends v2 and history keeps both.
        (await SendToAsync(HttpMethod.Post, NodePrice, Registration("125", expectedCurrentVersion: 7L), legacy)).Status
            .Should().Be(HttpStatusCode.Conflict);
        (await SendToAsync(HttpMethod.Post, NodePrice, Registration("125", expectedCurrentVersion: 1L), legacy)).Status
            .Should().Be(HttpStatusCode.OK);
        var retired = await SendToAsync(HttpMethod.Post, NodePrice, Registration("125", retire: true), legacy);
        retired.Result.GetProperty("status").GetString().Should().Be("Retired");

        var history = await SendToAsync(HttpMethod.Get, $"{NodePrice}/{Asset}/versions", token: legacy);
        history.Result.EnumerateArray().Select(row => row.GetProperty("version").GetInt64()).Should().Equal(3, 2, 1);

        // Same validator as the tenant path: a zero rate and a non-USD currency are refused, nothing is written.
        (await SendToAsync(HttpMethod.Post, NodePrice, Registration("0"), legacy)).Status.Should().Be(HttpStatusCode.BadRequest);
        (await SendToAsync(HttpMethod.Post, NodePrice, new
        {
            chainType = "Algorand", assetId = "1001", currencyCode = "EUR", unitsPerMinorUnit = "100", source = "operator-quote",
        }, legacy)).Status.Should().Be(HttpStatusCode.BadRequest);
        (await SendToAsync(HttpMethod.Get, $"{NodePrice}/{Asset}/versions", token: legacy)).Result.GetArrayLength().Should().Be(3);
    }

    [Fact]
    public async Task Named_admins_write_the_node_price_only_with_governance_write_and_a_recent_login_and_the_write_is_chained()
    {
        var root = await RootLoginAsync();
        var governance = await CreateActiveAdminAsync(root, root, "price-gov", "governance");
        var auditor = await CreateActiveAdminAsync(root, root, "price-audit", "auditor");
        var compliance = await CreateActiveAdminAsync(root, root, "price-kyc", "compliance");
        var stale = await CreateActiveAdminAsync(root, root, "price-stale", "governance");

        var written = await SendToAsync(HttpMethod.Post, NodePrice, Registration(), governance.Token);
        written.Status.Should().Be(HttpStatusCode.OK, written.Body.ToString());
        written.Result.GetProperty("note").GetString().Should().EndWith($"[by admin:{governance.Id}]");

        // Read-only roles read the price (every .read is in their set) but cannot write it; a role with neither cannot even read.
        (await SendToAsync(HttpMethod.Get, $"{NodePrice}/{Asset}", token: auditor.Token)).Status.Should().Be(HttpStatusCode.OK);
        var denied = await SendToAsync(HttpMethod.Post, NodePrice, Registration("999"), auditor.Token);
        denied.Status.Should().Be(HttpStatusCode.Forbidden);
        denied.Code.Should().Be(NodeAdminErrorCodes.PermissionDenied);
        (await SendToAsync(HttpMethod.Get, $"{NodePrice}/{Asset}", token: compliance.Token)).Code
            .Should().Be(NodeAdminErrorCodes.PermissionDenied);

        // Break-glass root never governs.
        (await SendToAsync(HttpMethod.Post, NodePrice, Registration("999"), root)).Code.Should().Be(NodeAdminErrorCodes.PermissionDenied);

        // Pricing is a money write: an old session is stepped up before the price moves.
        await AgeSessionAsync(stale.Token, TimeSpan.FromMinutes(11));
        var stepUp = await SendToAsync(HttpMethod.Post, NodePrice, Registration("999"), stale.Token);
        stepUp.Status.Should().Be(HttpStatusCode.Forbidden);
        stepUp.Code.Should().Be(NodeAdminErrorCodes.StepUpRequired);

        (await SendToAsync(HttpMethod.Get, $"{NodePrice}/{Asset}", token: governance.Token)).Result
            .GetProperty("unitsPerMinorUnit").GetString().Should().Be("100", "no denied write moved the price");
        (await AuditRowsAsync(root)).Should().Contain(row => row.GetProperty("actor").GetString() == "admin:" + governance.Id
            && row.GetProperty("action").GetString() == "POST /api/operator/fiat/price-schedule" && row.GetProperty("outcome").GetString() == "ok");
    }

    [Fact]
    public async Task A_tenant_key_or_a_member_login_cannot_write_the_node_default_and_the_tenants_own_schedule_still_works()
    {
        const string Untouched = "2002";
        const string UntouchedPath = "Algorand/2002";
        var legacy = await LegacyLoginAsync();
        var (memberId, memberToken) = await RegisterMemberAsync();
        var tenantKey = await MintTenantKeyAsync(legacy, memberId);

        // Operator route: refused for both, whatever they post.
        foreach (var credential in new[] { Bearer(memberToken), tenantKey })
        {
            using var response = await credential.PostAsJsonAsync(NodePrice, Registration("999", assetId: Untouched));
            response.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
        }

        // Tenant route: a member login holds no tenant credential and is not the operator.
        using (var response = await Bearer(memberToken).PostAsJsonAsync(TenantPrice, Registration("999", assetId: Untouched)))
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The tenant key still writes ITS OWN scope exactly as before (retire skips the KYB gate), and that lands in the tenant scope only.
        using (var response = await tenantKey.PostAsJsonAsync(TenantPrice, Registration("50", retire: true, assetId: Untouched)))
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using (var own = await tenantKey.GetAsync($"{TenantPrice}/{UntouchedPath}"))
            own.StatusCode.Should().Be(HttpStatusCode.OK);

        (await SendToAsync(HttpMethod.Get, $"{NodePrice}/{UntouchedPath}", token: legacy)).Status
            .Should().Be(HttpStatusCode.NotFound, "neither the member nor the tenant key wrote the node default");
    }

    [Fact]
    public async Task Operators_and_admins_with_money_read_reach_partitions_and_checkout_capability_and_others_do_not()
    {
        var legacy = await LegacyLoginAsync();
        var root = await RootLoginAsync();
        var auditor = await CreateActiveAdminAsync(root, root, "read-audit", "auditor");
        var compliance = await CreateActiveAdminAsync(root, root, "read-kyc", "compliance");

        // Admitted: the domain answers (no platform unit yet), not the token gate.
        (await SendToAsync(HttpMethod.Get, Partitions, token: legacy)).Status.Should().NotBe(HttpStatusCode.Unauthorized).And.NotBe(HttpStatusCode.Forbidden);
        (await SendToAsync(HttpMethod.Get, Partitions, token: auditor.Token)).Status.Should().NotBe(HttpStatusCode.Unauthorized).And.NotBe(HttpStatusCode.Forbidden);

        var capability = await SendToAsync(HttpMethod.Get, Capabilities, token: legacy);
        capability.Status.Should().Be(HttpStatusCode.OK, capability.Body.ToString());
        capability.Result.GetProperty("nodeCredit").GetProperty("canCredit").GetBoolean().Should().BeFalse("nothing is registered on a fresh node");
        capability.Result.GetProperty("nodeCredit").GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
        (await SendToAsync(HttpMethod.Get, Capabilities, token: auditor.Token)).Status.Should().Be(HttpStatusCode.OK);

        // Compliance holds kyc.read, not money.read.
        (await SendToAsync(HttpMethod.Get, Partitions, token: compliance.Token)).Code.Should().Be(NodeAdminErrorCodes.PermissionDenied);
        (await SendToAsync(HttpMethod.Get, Capabilities, token: compliance.Token)).Code.Should().Be(NodeAdminErrorCodes.PermissionDenied);
    }

    private async Task<string> LegacyLoginAsync()
    {
        var login = await SendToAsync(HttpMethod.Post, "/api/operator/session", new
        {
            username = NodePriceScheduleFactory.OperatorUsername,
            password = NodePriceScheduleFactory.OperatorPassword,
        });
        login.Status.Should().Be(HttpStatusCode.OK, login.Body.ToString());
        return login.Result.GetProperty("accessToken").GetString()!;
    }

    private async Task<(Guid Id, string Token)> RegisterMemberAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var email = $"member-{suffix}@example.test";
        const string password = "Correct-Horse-Battery-9!";
        var registered = await SendToAsync(HttpMethod.Post, "/api/user/register", new { username = $"member{suffix}", email, password });
        registered.Status.Should().Be(HttpStatusCode.OK, registered.Body.ToString());
        var login = await SendToAsync(HttpMethod.Post, "/api/user/login", new { email, password });
        login.Status.Should().Be(HttpStatusCode.OK, login.Body.ToString());
        return (Guid.Parse(registered.Result.GetProperty("id").GetString()!), login.Result.GetString()!);
    }

    private async Task<HttpClient> MintTenantKeyAsync(string operatorToken, Guid tenantUserId)
    {
        var issued = await SendToAsync(HttpMethod.Post, "/api/apikey/tenant", new { tenantUserId, name = "price-flow-tenant" }, operatorToken);
        issued.Status.Should().Be(HttpStatusCode.OK, issued.Body.ToString());
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", issued.Result.GetProperty("key").GetString());
        return client;
    }

    private HttpClient Bearer(string token)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task AgeSessionAsync(string token, TimeSpan age)
    {
        NodeAdminCrypto.TrySessionRecordId(SidOf(token), out var recordId).Should().BeTrue();
        using var scope = Factory.Services.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<ISurrealExecutor>();
        var response = await executor.ExecuteAsync(SurrealWriter.UpdateOnly<NodeAdminSession>(recordId)
            .Where(row => row.RevokedAt == null).Set(row => row.AuthTime, DateTimeOffset.UtcNow - age).Build(), CancellationToken.None);
        response.EnsureAllOk();
    }
}
