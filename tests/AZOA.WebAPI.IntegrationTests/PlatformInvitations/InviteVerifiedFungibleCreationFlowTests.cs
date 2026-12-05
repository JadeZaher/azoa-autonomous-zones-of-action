using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Admin;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.PlatformInvitations;

/// <summary>Invite verification on the fungible-creation value path (POST api/nft/fungible-mint); see Services/PlatformInvitations/AGENTS.md §gate.</summary>
public class InviteVerifiedFungibleCreationFlowTests : IntegrationTestBase
{
    private readonly AZOATestWebApplicationFactory _factory;

    public InviteVerifiedFungibleCreationFlowTests(AZOATestWebApplicationFactory factory) : base(factory) => _factory = factory;

    private WebApplicationFactory<Program> Node() => _factory.WithWebHostBuilder(host =>
    {
        host.UseSetting("Registration:Mode", "InviteOnly");
        host.UseSetting("Blockchain:Bridge:RealValueEnabled", "true");
        host.UseSetting("Auth:FrontendBaseUrl", "https://app.invites.test");
    });

    private static HttpClient Session(WebApplicationFactory<Program> host, Guid userId, bool @operator = false)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, userId.ToString());
        if (@operator) client.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    /// <summary>Registers through an operator invitation and returns the new user id.</summary>
    private static async Task<Guid> RegisterInvitedAsync(WebApplicationFactory<Program> host, bool verified)
    {
        using var op = Session(host, NodeOperatorIdentity.UserId, @operator: true);
        var invite = await op.PostAsJsonAsync("api/operator/invitations", new { kind = "dapp-builder", verified });
        invite.StatusCode.Should().Be(HttpStatusCode.Created, await invite.Content.ReadAsStringAsync());
        var token = (await Json(invite)).GetProperty("token").GetString();
        using var anonymous = host.CreateClient();
        var registered = await anonymous.PostAsJsonAsync("api/user/register", new
        {
            username = "inv" + Guid.NewGuid().ToString("N")[..12],
            email = $"fungible-{Guid.NewGuid():N}@example.test",
            password = "Correct-Horse-9!",
            inviteToken = token,
        });
        registered.StatusCode.Should().Be(HttpStatusCode.OK, await registered.Content.ReadAsStringAsync());
        return (await Json(registered)).GetProperty("result").GetProperty("id").GetGuid();
    }

    /// <summary>The member self-issues a signing key the way the sim driver does (POST api/apikey).</summary>
    private static async Task<HttpClient> SelfIssuedKeyAsync(WebApplicationFactory<Program> host, Guid userId)
    {
        using var member = Session(host, userId);
        var created = await member.PostAsJsonAsync("api/apikey", new { name = "zz-sim-onchain", scopes = "token:create:sign,units:issue,nft:mint" });
        created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", (await Json(created)).GetProperty("result").GetProperty("key").GetString());
        return client;
    }

    private static async Task<(HttpStatusCode Status, string Body)> MintAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/nft/fungible-mint")
        {
            Content = JsonContent.Create(new
            {
                name = "Sim Credit", unitName = "SIMC", chainType = "Simulated", total = 1000, decimals = 2, holonId = Guid.NewGuid(),
            }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task SaveScreeningAsync(WebApplicationFactory<Program> host, Guid userId, KycScreeningDecision decision)
    {
        using var scope = host.Services.CreateScope();
        var saved = await scope.ServiceProvider.GetRequiredService<IKycScreeningStore>().SaveResultAsync(new KycScreeningResult
        {
            Id = Guid.NewGuid().ToString("N"),
            LineageKey = "fungible-aml-" + userId.ToString("N"),
            SubjectUserId = userId.ToString("N"),
            QueryFullName = "Invited Builder",
            QueryBirthdayTimeFrom = "1990-01-01",
            Decision = decision,
            PolicyVersion = "invite-fungible-test",
            ScreenedAt = DateTimeOffset.UtcNow,
            CreatedDate = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        saved.IsError.Should().BeFalse(saved.Message);
    }

    private static bool KycRefused(string body) => body.Contains("KYC_FORBIDDEN", StringComparison.Ordinal);

    [Fact]
    public async Task An_invite_verified_member_creates_a_fungible_with_a_self_issued_key_and_with_a_session()
    {
        using var host = Node();
        var userId = await RegisterInvitedAsync(host, verified: true);

        using var key = await SelfIssuedKeyAsync(host, userId);
        var byKey = await MintAsync(key);
        KycRefused(byKey.Body).Should().BeFalse($"a verified invite passes the value gate (the node may still refuse later, e.g. custody disabled); got {(int)byKey.Status} {byKey.Body}");

        using var session = Session(host, userId);
        var bySession = await MintAsync(session);
        KycRefused(bySession.Body).Should().BeFalse($"got {(int)bySession.Status} {bySession.Body}");

        var summary = (await Json(await Session(host, userId).GetAsync("api/kyc/status/summary"))).GetProperty("result");
        summary.GetProperty("source").GetString().Should().Be("invitation");
    }

    [Fact]
    public async Task Unverified_invitees_and_invitees_under_an_AML_hold_stay_refused_and_the_summary_agrees_with_the_gate()
    {
        using var host = Node();

        var unverified = await RegisterInvitedAsync(host, verified: false);
        using (var key = await SelfIssuedKeyAsync(host, unverified))
            KycRefused((await MintAsync(key)).Body).Should().BeTrue("an unverified invite grants nothing");

        var held = await RegisterInvitedAsync(host, verified: true);
        await SaveScreeningAsync(host, held, KycScreeningDecision.MANUAL_REVIEW);
        using (var key = await SelfIssuedKeyAsync(host, held))
            KycRefused((await MintAsync(key)).Body).Should().BeTrue("an invite attestation never masks an AML hold");
        var summary = (await Json(await Session(host, held).GetAsync("api/kyc/status/summary"))).GetProperty("result");
        summary.GetProperty("isVerified").GetBoolean().Should().BeFalse("the summary must not report a verification the gate refuses");
        summary.GetProperty("status").GetString().Should().Be("IN_REVIEW", "a neutral state: the subject is never told about an AML review");
        summary.TryGetProperty("amlHold", out _).Should().BeFalse();
        (summary.TryGetProperty("source", out var source) ? source.GetString() : null).Should().BeNull();
    }

    /// <summary>Summary invariant: <c>isVerified</c> equals the real value gate, and the operator diagnosis names the reason.</summary>
    [Theory]
    [InlineData("invite", null, true, "invite-attestation", null)]
    [InlineData("invite", KycScreeningDecision.HIT, false, "aml-hold", "unresolved-hit")]
    [InlineData("invite", KycScreeningDecision.MANUAL_REVIEW, false, "aml-hold", "lineage-not-cleared")]
    [InlineData("operator", null, true, "operator-attestation", null)]
    [InlineData("operator", KycScreeningDecision.HIT, false, "aml-hold", "unresolved-hit")]
    [InlineData("operator", KycScreeningDecision.MANUAL_REVIEW, false, "aml-hold", "lineage-not-cleared")]
    [InlineData("rejected-invite", null, false, "vendor-rejected", null)]
    [InlineData("rejected-then-pending", null, false, "vendor-rejected", null)]
    [InlineData("rejected-expired", null, false, "vendor-rejected", null)]
    [InlineData("none", null, false, "no-verification", null)]
    public async Task The_summary_says_verified_exactly_when_the_gate_allows(
        string source, KycScreeningDecision? screening, bool expectAllowed, string factor, string? holdCause)
    {
        using var host = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Registration:Mode", "InviteOnly");
            builder.UseSetting("Kyc:OperatorAttestation:Enabled", "true");
            builder.UseSetting("Auth:FrontendBaseUrl", "https://app.invites.test");
        });
        var userId = await RegisterInvitedAsync(host, verified: source is "invite" or "rejected-invite" or "rejected-then-pending" or "rejected-expired");
        using var op = Session(host, NodeOperatorIdentity.UserId, @operator: true);
        if (source == "operator")
            (await op.PostAsJsonAsync($"api/operator/users/{userId}/kyc-attestation", new { reason = "invariant table" })).EnsureSuccessStatusCode();
        if (source.StartsWith("rejected", StringComparison.Ordinal))
            await SeedSubmissionAsync(host, userId, KycStatus.REJECTED, TimeSpan.FromMinutes(30), source == "rejected-expired" ? TimeSpan.FromDays(-1) : TimeSpan.FromDays(30));
        if (source == "rejected-then-pending")
            await SeedSubmissionAsync(host, userId, KycStatus.PENDING, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));
        if (screening is { } decision)
            await SaveScreeningAsync(host, userId, decision);

        bool gateAllows;
        using (var scope = host.Services.CreateScope())
            gateAllows = !(await scope.ServiceProvider.GetRequiredService<AZOA.WebAPI.Interfaces.IRealValueKycGate>().RequireCurrentApprovalAsync(userId)).IsError;
        gateAllows.Should().Be(expectAllowed);

        var summary = (await Json(await Session(host, userId).GetAsync("api/kyc/status/summary"))).GetProperty("result");
        summary.GetProperty("isVerified").GetBoolean().Should().Be(gateAllows);
        if (screening is not null)
            summary.GetProperty("status").GetString().Should().Be("IN_REVIEW");

        var diagnosis = (await Json(await op.GetAsync($"api/operator/users/{userId}/verification-diagnosis"))).GetProperty("result");
        diagnosis.GetProperty("allowed").GetBoolean().Should().Be(gateAllows);
        diagnosis.GetProperty("factor").GetString().Should().Be(factor);
        (diagnosis.TryGetProperty("holdCause", out var cause) ? cause.GetString() : null).Should().Be(holdCause);
    }

    [Fact]
    public async Task A_latest_decisive_REJECTED_verdict_keeps_an_invitee_refused()
    {
        using var host = Node();
        var userId = await RegisterInvitedAsync(host, verified: true);
        using (var scope = host.Services.CreateScope())
        {
            var id = Guid.NewGuid().ToString("N");
            var saved = await scope.ServiceProvider.GetRequiredService<IKycStore>().UpsertSubmissionAsync(new KycSubmission
            {
                Id = id, UserId = userId.ToString("N"), Provider = KycProvider.MANUAL, ProviderKey = "manual", ProviderSessionId = id,
                Status = KycStatus.REJECTED, SubmittedAt = DateTimeOffset.UtcNow, CreatedDate = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            });
            saved.IsError.Should().BeFalse(saved.Message);
        }
        using var key = await SelfIssuedKeyAsync(host, userId);
        KycRefused((await MintAsync(key)).Body).Should().BeTrue("a vendor rejection outranks the invite attestation");
    }

    [Fact]
    public async Task An_invitee_who_became_a_KYB_attested_tenant_creates_a_fungible_with_a_self_issued_key()
    {
        // Production shape: test posture (real value off), operator attestations on, tenant key minted, KYB attested.
        using var host = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Registration:Mode", "InviteOnly");
            builder.UseSetting("Kyc:OperatorAttestation:Enabled", "true");
            builder.UseSetting("Auth:FrontendBaseUrl", "https://app.invites.test");
        });
        var userId = await RegisterInvitedAsync(host, verified: true);
        using var op = Session(host, NodeOperatorIdentity.UserId, @operator: true);
        var tenantKey = await op.PostAsJsonAsync("api/apikey/tenant", new { tenantUserId = userId, name = "zz-sim-tenant" });
        tenantKey.StatusCode.Should().Be(HttpStatusCode.OK, await tenantKey.Content.ReadAsStringAsync());
        var kyb = await op.PostAsJsonAsync($"api/operator/tenants/{userId}/kyb-attestation", new { reason = "sim tenant" });
        kyb.StatusCode.Should().Be(HttpStatusCode.OK, await kyb.Content.ReadAsStringAsync());

        using var key = await SelfIssuedKeyAsync(host, userId);
        var minted = await MintAsync(key);
        KycRefused(minted.Body).Should().BeFalse($"got {(int)minted.Status} {minted.Body}");
    }

    private static async Task SeedSubmissionAsync(WebApplicationFactory<Program> host, Guid userId, KycStatus status, TimeSpan age, TimeSpan expiresIn)
    {
        using var scope = host.Services.CreateScope();
        var id = Guid.NewGuid().ToString("N");
        var submitted = DateTimeOffset.UtcNow - age;
        (await scope.ServiceProvider.GetRequiredService<IKycStore>().UpsertSubmissionAsync(new KycSubmission
        {
            Id = id, UserId = userId.ToString("N"), Provider = KycProvider.MANUAL, ProviderKey = "manual", ProviderSessionId = id,
            Status = status, SubmittedAt = submitted, CreatedDate = submitted, ModifiedDate = submitted, ExpiresAt = DateTimeOffset.UtcNow + expiresIn,
        })).IsError.Should().BeFalse();
    }

    [Fact]
    public async Task An_operator_attestation_does_not_count_once_the_node_is_in_a_real_value_posture()
    {
        using var testNode = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Registration:Mode", "InviteOnly");
            builder.UseSetting("Kyc:OperatorAttestation:Enabled", "true");
        });
        var userId = await RegisterInvitedAsync(testNode, verified: false);
        using (var op = Session(testNode, NodeOperatorIdentity.UserId, @operator: true))
            (await op.PostAsJsonAsync($"api/operator/users/{userId}/kyc-attestation", new { reason = "posture row" })).EnsureSuccessStatusCode();

        using var liveNode = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Registration:Mode", "InviteOnly");
            builder.UseSetting("Kyc:OperatorAttestation:Enabled", "true");
            builder.UseSetting("Blockchain:Bridge:RealValueEnabled", "true");
        });
        using var liveOp = Session(liveNode, NodeOperatorIdentity.UserId, @operator: true);
        var diagnosis = (await Json(await liveOp.GetAsync($"api/operator/users/{userId}/verification-diagnosis"))).GetProperty("result");
        diagnosis.GetProperty("allowed").GetBoolean().Should().BeFalse("an attestation is stranded the moment the node goes live");
        diagnosis.GetProperty("factor").GetString().Should().Be("no-verification");
        (await Json(await Session(liveNode, userId).GetAsync("api/kyc/status/summary"))).GetProperty("result")
            .GetProperty("isVerified").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task An_invite_verified_member_under_an_AML_hit_is_listed_for_review_and_a_clear_decision_lifts_the_hold()
    {
        using var host = Node();
        var userId = await RegisterInvitedAsync(host, verified: true);
        await SaveScreeningAsync(host, userId, KycScreeningDecision.HIT);
        using var op = Session(host, NodeOperatorIdentity.UserId, @operator: true);

        JsonElement? item = null;
        string? cursor = null;
        do
        {
            var page = (await Json(await op.GetAsync("api/operator/kyc/aml-reviews?limit=100" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"))))
                .GetProperty("result");
            foreach (var row in page.GetProperty("items").EnumerateArray())
                if (row.GetProperty("userId").GetGuid() == userId) item = row;
            cursor = page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        } while (item is null && cursor is not null);
        item.Should().NotBeNull("an attestation-only member's hold must reach the review queue");

        var decided = await op.PostAsJsonAsync($"api/operator/kyc/aml-reviews/{userId}/decision", new
        {
            decision = "clear", reason = "false positive", expectedScreeningId = item!.Value.GetProperty("screeningId").GetString(),
        });
        decided.StatusCode.Should().Be(HttpStatusCode.OK, await decided.Content.ReadAsStringAsync());

        using var key = await SelfIssuedKeyAsync(host, userId);
        KycRefused((await MintAsync(key)).Body).Should().BeFalse("the cleared hold no longer refuses the value gate");
    }
}
