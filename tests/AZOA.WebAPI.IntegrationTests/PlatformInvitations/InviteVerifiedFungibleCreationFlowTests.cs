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
        summary.GetProperty("amlHold").GetBoolean().Should().BeTrue();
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
}
