using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Models.DeveloperAccess;
using AZOA.WebAPI.Models.DevKit;
using AZOA.WebAPI.Models.Responses;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AZOA.WebAPI.IntegrationTests.Controllers;

/// <summary>
/// Developer-tool login through the real host, auth and SurrealDB: pair, approve, redeem once, call as the key, sign out.
/// See Services/DevKit/AGENTS.md. The clock is stepped by the test so poll spacing and expiry need no sleeping.
/// </summary>
public class DevKitPairingFlowTests : IntegrationTestBase
{
    private readonly AZOATestWebApplicationFactory _factory;

    public DevKitPairingFlowTests(AZOATestWebApplicationFactory factory) : base(factory) => _factory = factory;

    private sealed class SteppedClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed record Host(WebApplicationFactory<Program> Server, SteppedClock Clock);

    private Host NewHost(params (string Key, string Value)[] settings)
    {
        var clock = new SteppedClock();
        var server = _factory.WithWebHostBuilder(host =>
        {
            host.UseSetting("DeveloperAccess:AutoApprove", "true");
            host.UseSetting("DevKit:VerificationBaseUrl", "https://devkit.example.org");
            foreach (var (key, value) in settings)
                host.UseSetting(key, value);
            host.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        return new Host(server, clock);
    }

    private static HttpClient MemberOn(Host host, Guid memberId)
    {
        var client = host.Server.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, memberId.ToString());
        client.DefaultRequestHeaders.Add(TestAuthHandler.DappRoleHeaderName, AzoaDappRoles.User);
        return client;
    }

    private static HttpClient KeyOn(Host host, string rawKey)
    {
        var client = host.Server.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", rawKey);
        return client;
    }

    /// <summary>A member who holds developer access (auto-approved in this test posture).</summary>
    private async Task<HttpClient> DeveloperAsync(Host host)
    {
        var member = await SeedUserAsync();
        var client = MemberOn(host, member.Id);
        (await client.PostAsJsonAsync("api/developer-access/requests", new DeveloperAccessRequestBody { Purpose = "A rota app for our co-op" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return client;
    }

    private sealed record Tool(string Verifier, string Challenge);

    private static Tool NewTool()
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return new Tool(verifier, challenge);
    }

    private async Task<DevKitPairingStarted> StartAsync(Host host, Tool tool, string clientName = "Claude Code")
    {
        using var anonymous = host.Server.CreateClient();
        var response = await anonymous.PostAsJsonAsync("api/devkit/pairings",
            new DevKitPairingStartBody { ClientName = clientName, Preset = "author", CodeChallenge = tool.Challenge });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await ReadResultAsync<DevKitPairingStarted>(response))!.Result!;
    }

    private static async Task<HttpResponseMessage> PollAsync(Host host, string pairingId, string verifier)
    {
        using var anonymous = host.Server.CreateClient();
        return await anonymous.PostAsJsonAsync($"api/devkit/pairings/{pairingId}/token", new DevKitTokenBody { CodeVerifier = verifier });
    }

    private static Task<HttpResponseMessage> LookupAsync(HttpClient member, string code)
        => member.PostAsJsonAsync("api/devkit/pairings/lookup", new DevKitCodeBody { Code = code });

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient member, string code)
        => member.PostAsJsonAsync("api/devkit/pairings/approve", new DevKitCodeBody { Code = code });

    private async Task<string?> CodeOfAsync(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<AZOAResult<object>>(JsonOptions))?.Code;

    /// <summary>Runs the whole pairing and returns the minted key.</summary>
    private async Task<string> PairAsync(Host host, HttpClient developer, string clientName = "Claude Code")
    {
        var tool = NewTool();
        var started = await StartAsync(host, tool, clientName);
        (await ApproveAsync(developer, started.UserCode)).StatusCode.Should().Be(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromSeconds(6));
        var redeemed = await PollAsync(host, started.PairingId, tool.Verifier);
        redeemed.StatusCode.Should().Be(HttpStatusCode.OK, await redeemed.Content.ReadAsStringAsync());
        return (await ReadResultAsync<DevKitTokenView>(redeemed))!.Result!.Key;
    }

    [Fact]
    public async Task Pair_approve_redeem_once_call_as_the_key_then_sign_out()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost();
        using var developer = await DeveloperAsync(host);
        var tool = NewTool();
        var started = await StartAsync(host, tool, "My Tool");
        started.UserCode.Should().MatchRegex("^[A-HJKMNP-Z2-9]{8}$");
        started.IntervalSeconds.Should().Be(5);
        started.ExpiresInSeconds.Should().Be(600);

        var pending = await PollAsync(host, started.PairingId, tool.Verifier);
        pending.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CodeOfAsync(pending)).Should().Be(DevKitCodes.AuthorizationPending);
        var tooFast = await PollAsync(host, started.PairingId, tool.Verifier);
        tooFast.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await CodeOfAsync(tooFast)).Should().Be(DevKitCodes.SlowDown);

        // The member types the code loosely (lowercase, hyphen); the screen shows who asked and what it allows.
        var typed = started.UserCode[..4].ToLowerInvariant() + "-" + started.UserCode[4..];
        var lookup = await LookupAsync(developer, typed);
        lookup.StatusCode.Should().Be(HttpStatusCode.OK, await lookup.Content.ReadAsStringAsync());
        var shown = (await ReadResultAsync<DevKitPairingView>(lookup))!.Result!;
        shown.ClientName.Should().Be("My Tool");
        shown.KeyLifetimeDays.Should().Be(14);
        shown.Permissions.Should().BeEquivalentTo(DevKitPresets.AuthorScopeDescriptions);
        (await ApproveAsync(developer, typed)).StatusCode.Should().Be(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromSeconds(6));
        var redeemed = await PollAsync(host, started.PairingId, tool.Verifier);
        redeemed.StatusCode.Should().Be(HttpStatusCode.OK, await redeemed.Content.ReadAsStringAsync());
        var token = (await ReadResultAsync<DevKitTokenView>(redeemed))!.Result!;
        token.Key.Should().StartWith("azoa_");
        token.Scopes.Should().Be("dapp:develop,action:execute");
        token.ExpiresAt.Should().BeCloseTo(host.Clock.GetUtcNow().UtcDateTime.AddDays(14), TimeSpan.FromMinutes(1));

        host.Clock.Advance(TimeSpan.FromSeconds(6));
        var second = await PollAsync(host, started.PairingId, tool.Verifier);
        second.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a pairing yields its key once");
        (await second.Content.ReadAsStringAsync()).Should().NotContain("azoa_");

        using var asKey = KeyOn(host, token.Key);
        var whoami = await asKey.GetAsync("api/devkit/whoami");
        whoami.StatusCode.Should().Be(HttpStatusCode.OK, await whoami.Content.ReadAsStringAsync());
        var who = (await ReadResultAsync<DevKitWhoAmIView>(whoami))!.Result!;
        who.KeyName.Should().Be("AZOA DevKit (My Tool)");
        who.Scopes.Should().Equal("dapp:develop", "action:execute");
        who.IsTestEnvironment.Should().BeTrue();

        (await asKey.DeleteAsync("api/devkit/session")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await asKey.GetAsync("api/devkit/whoami")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the key revoked itself");
    }

    [Fact]
    public async Task A_wrong_verifier_never_gets_the_key_even_after_approval()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost();
        using var developer = await DeveloperAsync(host);
        var tool = NewTool();
        var started = await StartAsync(host, tool);
        (await ApproveAsync(developer, started.UserCode)).StatusCode.Should().Be(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromSeconds(6));
        var thief = await PollAsync(host, started.PairingId, NewTool().Verifier);
        thief.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CodeOfAsync(thief)).Should().Be(DevKitCodes.InvalidGrant);
        (await thief.Content.ReadAsStringAsync()).Should().NotContain("azoa_");

        host.Clock.Advance(TimeSpan.FromSeconds(6));
        (await PollAsync(host, started.PairingId, tool.Verifier)).StatusCode.Should().Be(HttpStatusCode.OK, "the thief's attempt consumed nothing");
    }

    [Fact]
    public async Task A_member_without_developer_access_cannot_approve()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost();
        var plain = await SeedUserAsync();
        using var plainMember = MemberOn(host, plain.Id);
        var tool = NewTool();
        var started = await StartAsync(host, tool);

        var refused = await ApproveAsync(plainMember, started.UserCode);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await CodeOfAsync(refused)).Should().Be(DeveloperAccessCodes.Required);

        var poll = await PollAsync(host, started.PairingId, tool.Verifier);
        (await CodeOfAsync(poll)).Should().Be(DevKitCodes.AuthorizationPending, "the refusal left the pairing waiting");
    }

    [Fact]
    public async Task Outside_a_test_posture_nothing_pairs()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost(("Blockchain:Bridge:RealValueEnabled", "true"));
        using var anonymous = host.Server.CreateClient();

        var response = await anonymous.PostAsJsonAsync("api/devkit/pairings",
            new DevKitPairingStartBody { ClientName = "Tool", Preset = "author", CodeChallenge = NewTool().Challenge });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await CodeOfAsync(response)).Should().Be(DevKitCodes.Unavailable);
    }

    [Fact]
    public async Task An_expired_pairing_cannot_be_redeemed_and_a_denied_one_says_so()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost();
        using var developer = await DeveloperAsync(host);

        var lapsedTool = NewTool();
        var lapsed = await StartAsync(host, lapsedTool);
        host.Clock.Advance(TimeSpan.FromSeconds(601));
        var late = await PollAsync(host, lapsed.PairingId, lapsedTool.Verifier);
        late.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await CodeOfAsync(late)).Should().Be(DevKitCodes.ExpiredToken);
        (await ApproveAsync(developer, lapsed.UserCode)).StatusCode.Should().Be(HttpStatusCode.NotFound, "an expired code is simply not found");

        var refusedTool = NewTool();
        var refused = await StartAsync(host, refusedTool);
        var deny = await developer.PostAsJsonAsync("api/devkit/pairings/deny", new DevKitCodeBody { Code = refused.UserCode });
        deny.StatusCode.Should().Be(HttpStatusCode.OK, await deny.Content.ReadAsStringAsync());
        host.Clock.Advance(TimeSpan.FromSeconds(6));
        var poll = await PollAsync(host, refused.PairingId, refusedTool.Verifier);
        poll.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await CodeOfAsync(poll)).Should().Be(DevKitCodes.AccessDenied);
    }

    [Fact]
    public async Task Five_wrong_codes_lock_that_member_out_even_for_the_right_code_but_not_other_members()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost();
        using var guesser = await DeveloperAsync(host);
        using var bystander = await DeveloperAsync(host);
        var started = await StartAsync(host, NewTool());

        for (var guess = 0; guess < 5; guess++)
            (await LookupAsync(guesser, "AAAAAAAA")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var locked = await LookupAsync(guesser, started.UserCode);
        locked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await CodeOfAsync(locked)).Should().Be(DevKitCodes.TooManyAttempts);

        (await LookupAsync(bystander, started.UserCode)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Refused_attempts_do_not_extend_the_lockout()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost();
        using var guesser = await DeveloperAsync(host);
        for (var guess = 0; guess < 5; guess++)
            await LookupAsync(guesser, "AAAAAAAA");
        for (var retry = 0; retry < 6; retry++)
            (await LookupAsync(guesser, "AAAAAAAA")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        // The window is 10 minutes; the retries above wrote nothing, so the next window starts clean.
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        var started = await StartAsync(host, NewTool());
        (await LookupAsync(guesser, started.UserCode)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Concurrent_redeems_of_one_approved_pairing_mint_exactly_one_key()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost(("DevKit:PollIntervalSeconds", "0"));
        using var developer = await DeveloperAsync(host);
        var tool = NewTool();
        var started = await StartAsync(host, tool);
        (await ApproveAsync(developer, started.UserCode)).StatusCode.Should().Be(HttpStatusCode.OK);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PollAsync(host, started.PairingId, tool.Verifier)));

        responses.Count(response => response.StatusCode == HttpStatusCode.OK).Should().Be(1);
        responses.Where(response => response.StatusCode != HttpStatusCode.OK).Should().OnlyContain(response => response.StatusCode == HttpStatusCode.BadRequest);
        var keys = (await ReadResultAsync<List<ApiKeyInfo>>(await developer.GetAsync("api/apikey")))!.Result!;
        keys.Count(key => key.Name == "AZOA DevKit (Claude Code)").Should().Be(1);
    }

    [Fact]
    public async Task A_key_that_signed_in_through_the_kit_cannot_create_more_keys()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost();
        using var developer = await DeveloperAsync(host);
        using var asKey = KeyOn(host, await PairAsync(host, developer));

        var attempt = await asKey.PostAsJsonAsync("api/apikey", new CreateApiKeyRequest { Name = "spawned", Scopes = AzoaScopes.DappDevelop }, JsonOptions);

        attempt.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);

        // The DevKit name prefix is reserved: a login-authenticated member cannot mint a key that passes for a developer-tool sign-in.
        var lookalike = await developer.PostAsJsonAsync("api/apikey", new CreateApiKeyRequest { Name = "\uFF21\uFF3A\uFF2F\uFF21 DevKit (Claude Code)", Scopes = AzoaScopes.DappDevelop }, JsonOptions);
        lookalike.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var keys = (await ReadResultAsync<List<ApiKeyInfo>>(await developer.GetAsync("api/apikey")))!.Result!;
        keys.Should().ContainSingle("only the pairing's own key exists").Which.Name.Should().Be("AZOA DevKit (Claude Code)");
    }

    [Fact]
    public async Task Start_refuses_other_presets_and_malformed_challenges()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var host = NewHost();
        using var anonymous = host.Server.CreateClient();
        var valid = NewTool().Challenge;
        var bodies = new[]
        {
            new DevKitPairingStartBody { ClientName = "T", Preset = "admin", CodeChallenge = valid },
            new DevKitPairingStartBody { ClientName = "T", Preset = null, CodeChallenge = valid },
            new DevKitPairingStartBody { ClientName = "T", Preset = "author", CodeChallenge = valid[..42] },
            new DevKitPairingStartBody { ClientName = "T", Preset = "author", CodeChallenge = valid[..42] + "=" },
            new DevKitPairingStartBody { ClientName = "T", Preset = "author", CodeChallenge = null },
        };

        foreach (var body in bodies)
        {
            var response = await anonymous.PostAsJsonAsync("api/devkit/pairings", body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{body.Preset}/{body.CodeChallenge}");
        }
    }

    [Fact]
    public async Task Start_refuses_without_a_public_origin_and_links_absolutely_from_any_fallback()
    {
        Skip.IfNot(await SkipIfSurrealDbUnavailableAsync(), "SurrealDB unavailable");
        var none = NewHost(("DevKit:VerificationBaseUrl", ""), ("Auth:FrontendBaseUrl", ""), ("Oidc:FrontendBaseUrl", ""));
        using var anonymous = none.Server.CreateClient();
        var refused = await anonymous.PostAsJsonAsync("api/devkit/pairings",
            new DevKitPairingStartBody { ClientName = "T", Preset = "author", CodeChallenge = NewTool().Challenge });
        refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await CodeOfAsync(refused)).Should().Be(DevKitCodes.NotConfigured);

        var viaOidc = NewHost(("DevKit:VerificationBaseUrl", "/relative"), ("Auth:FrontendBaseUrl", ""), ("Oidc:FrontendBaseUrl", "https://app.example.org/"));
        (await StartAsync(viaOidc, NewTool())).VerificationUrl.Should().Be("https://app.example.org/devkit-pair");
    }
}
