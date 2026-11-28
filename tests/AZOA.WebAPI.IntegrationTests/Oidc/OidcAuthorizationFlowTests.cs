using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.Oidc;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.Oidc;

/// <summary>Drives the OP end to end over real HTTP; the "frontend" step is a <c>complete</c> call with a login session.</summary>
public sealed class OidcAuthorizationFlowTests(OidcTestFactory factory) : IClassFixture<OidcTestFactory>, IAsyncLifetime
{
    private readonly HttpClient _protocol = factory.CreateProtocolClient();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _protocol.Dispose();
        return Task.CompletedTask;
    }

    private async Task<(Guid UserId, HttpClient Session)> SignedInUserAsync(string? email = null)
    {
        var userId = await OidcFlow.SeedUserAsync(factory.Services, email);
        return (userId, factory.CreateSessionClient(userId));
    }

    [Fact]
    public async Task AuthorizeCodePkce_ToTokenToUserInfo_ReturnsPairwiseSubject()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var (userId, session) = await SignedInUserAsync();
        var verifier = OidcFlow.NewVerifier();

        var (code, redirect) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier, scope: "openid email profile");
        OidcFlow.Param(redirect, "state").Should().Be("st1");
        redirect.GetLeftPart(UriPartial.Path).Should().Be(OidcFlow.RedirectUri);

        var tokens = await OidcFlow.TokensAsync(_protocol, clientId, code, verifier);
        tokens.GetProperty("token_type").GetString().Should().Be("Bearer");
        tokens.TryGetProperty("refresh_token", out _).Should().BeFalse("v1 issues no refresh token");

        var idToken = await OidcFlow.ValidateAgainstJwksAsync(_protocol, tokens.GetProperty("id_token").GetString()!, clientId);
        idToken.Claims.Single(c => c.Type == "nonce").Value.Should().Be("n1");
        idToken.Claims.Single(c => c.Type == "sub").Value.Should().NotContain(userId.ToString("N"), "sub is pairwise, never the user id");
        idToken.Claims.Should().NotContain(c => c.Type == "email", "no mailbox proof exists yet");

        using var info = await OidcFlow.UserInfoAsync(_protocol, tokens.GetProperty("access_token").GetString()!);
        info.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await info.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("sub").GetString().Should().Be(idToken.Subject);
        body.TryGetProperty("email", out _).Should().BeFalse();
    }

    public static TheoryData<string> NonConformingRequests() => new()
    {
        "plain", "no-challenge", "response-type-token", "prompt-none",
    };

    [Theory]
    [MemberData(nameof(NonConformingRequests))]
    public async Task Authorize_RefusesNonConformingRequests_ByRedirectingTheErrorToTheClient(string defect)
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var verifier = OidcFlow.NewVerifier();
        var query = OidcFlow.Query(clientId, verifier);
        query = defect switch
        {
            "plain" => OidcFlow.Query(clientId, verifier, method: "plain"),
            "no-challenge" => string.Join('&', query.Split('&').Where(p => !p.StartsWith("code_challenge"))),
            "response-type-token" => query.Replace("response_type=code", "response_type=token"),
            _ => OidcFlow.Query(clientId, verifier, extra: "prompt=none"),
        };

        using var response = await _protocol.GetAsync("connect/authorize?" + query);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Redirect, HttpStatusCode.Found, HttpStatusCode.SeeOther);
        var target = response.Headers.Location!;
        target.GetLeftPart(UriPartial.Path).Should().Be(OidcFlow.RedirectUri, "after client and redirect_uri validate, errors go to the client");
        OidcFlow.Param(target, "error").Should().Be(defect == "response-type-token" ? "unsupported_response_type" : "invalid_request");
        OidcFlow.Param(target, "state").Should().Be("st1");
    }

    [Fact]
    public async Task Authorize_NeverRedirectsToAnUnregisteredRedirectUriOrRetiredClient()
    {
        var active = await OidcFlow.SeedClientAsync(factory.Services);
        var retired = await OidcFlow.SeedClientAsync(factory.Services, status: "retired");
        var verifier = OidcFlow.NewVerifier();
        var queries = new[]
        {
            OidcFlow.Query(active, verifier, redirectUri: OidcFlow.RedirectUri + "/extra"),   // prefix match must not pass
            OidcFlow.Query(active, verifier, redirectUri: "https://evil.test/cb"),
            OidcFlow.Query(retired, verifier),
            OidcFlow.Query("c_unknown", verifier),
        };

        foreach (var query in queries)
        {
            using var response = await _protocol.GetAsync("connect/authorize?" + query);
            var target = response.Headers.Location;
            (target is null || target.ToString().StartsWith(OidcTestFactory.FrontendBaseUrl + "/oidc/error", StringComparison.Ordinal))
                .Should().BeTrue($"'{query}' must land on the frontend error page, not the relying party");
            target?.Host.Should().NotBe("rp.example.test").And.NotBe("evil.test");
        }
    }

    [Fact]
    public async Task Token_WrongVerifier_IsInvalidGrant_AndSpendsCode()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var (_, session) = await SignedInUserAsync();
        var verifier = OidcFlow.NewVerifier();
        var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier);

        using var wrong = await OidcFlow.ExchangeAsync(_protocol, clientId, code, OidcFlow.NewVerifier());
        using var retryWithRightVerifier = await OidcFlow.ExchangeAsync(_protocol, clientId, code, verifier);

        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await wrong.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
        retryWithRightVerifier.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a failed attempt consumes the code");
        (await retryWithRightVerifier.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Token_ReplayedCode_RevokesIssuedAccessToken()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var (_, session) = await SignedInUserAsync();
        var verifier = OidcFlow.NewVerifier();
        var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier);
        var accessToken = (await OidcFlow.TokensAsync(_protocol, clientId, code, verifier)).GetProperty("access_token").GetString()!;
        using (var before = await OidcFlow.UserInfoAsync(_protocol, accessToken))
            before.StatusCode.Should().Be(HttpStatusCode.OK);

        using var replay = await OidcFlow.ExchangeAsync(_protocol, clientId, code, verifier);

        replay.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var after = await OidcFlow.UserInfoAsync(_protocol, accessToken);
        after.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a replayed code means the first redemption was hostile");
    }

    [Fact]
    public async Task PairwiseSub_DiffersPerClient_StableAcrossLogins()
    {
        var clientA = await OidcFlow.SeedClientAsync(factory.Services);
        var clientB = await OidcFlow.SeedClientAsync(factory.Services);
        var (_, session) = await SignedInUserAsync();

        async Task<string> SubAsync(string clientId)
        {
            var verifier = OidcFlow.NewVerifier();
            var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier);
            var tokens = await OidcFlow.TokensAsync(_protocol, clientId, code, verifier);
            return OidcFlow.Read(tokens.GetProperty("id_token").GetString()!).Subject;
        }

        var first = await SubAsync(clientA);
        var again = await SubAsync(clientA);
        var other = await SubAsync(clientB);

        again.Should().Be(first);
        other.Should().NotBe(first);
    }

    [Fact]
    public async Task AzoaId_FirstPartyClient_Receives()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, firstParty: true);
        var (userId, session) = await SignedInUserAsync();
        var verifier = OidcFlow.NewVerifier();

        var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier, scope: "openid azoa", shareAzoaId: false);
        var idToken = OidcFlow.Read((await OidcFlow.TokensAsync(_protocol, clientId, code, verifier)).GetProperty("id_token").GetString()!);

        idToken.Claims.Single(c => c.Type == "azoa_id").Value.Should().Be(userId.ToString("N"));
    }

    [Fact]
    public async Task AzoaId_ThirdParty_OnlyWithPerSiteConsent()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var (_, session) = await SignedInUserAsync();

        async Task<IEnumerable<string>> ClaimTypesAsync(bool share)
        {
            var verifier = OidcFlow.NewVerifier();
            var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier, scope: "openid azoa", shareAzoaId: share);
            return OidcFlow.Read((await OidcFlow.TokensAsync(_protocol, clientId, code, verifier)).GetProperty("id_token").GetString()!)
                .Claims.Select(c => c.Type).ToList();
        }

        (await ClaimTypesAsync(share: false)).Should().NotContain("azoa_id", "silently absent, never an error");
        (await ClaimTypesAsync(share: true)).Should().Contain("azoa_id");
    }

    [Fact]
    public async Task AzoaId_ConsentRevoked_Disappears()
    {
        var tenantId = await OidcFlow.SeedUserAsync(factory.Services);
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, tenantId: tenantId);
        var (_, session) = await SignedInUserAsync();
        var verifier = OidcFlow.NewVerifier();
        var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier, scope: "openid azoa", shareAzoaId: true);
        var accessToken = (await OidcFlow.TokensAsync(_protocol, clientId, code, verifier)).GetProperty("access_token").GetString()!;
        using (var shared = await OidcFlow.UserInfoAsync(_protocol, accessToken))
            (await shared.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("azoa_id", out _).Should().BeTrue();

        using var toggle = await session.PutAsJsonAsync($"connect/account/memberships/{tenantId}/sharing", new { shareAzoaId = false });

        toggle.IsSuccessStatusCode.Should().BeTrue();
        using var afterRevoke = await OidcFlow.UserInfoAsync(_protocol, accessToken);
        (await afterRevoke.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("azoa_id", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Email_EmittedOnlyAfterMailboxProof_NeverForShell()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        const string email = "ada@person.test";
        var (userId, session) = await SignedInUserAsync(email);

        async Task<IReadOnlyList<System.Security.Claims.Claim>> IdClaimsAsync()
        {
            var verifier = OidcFlow.NewVerifier();
            var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier, scope: "openid email");
            return OidcFlow.Read((await OidcFlow.TokensAsync(_protocol, clientId, code, verifier)).GetProperty("id_token").GetString()!).Claims.ToList();
        }

        (await IdClaimsAsync()).Should().NotContain(c => c.Type == "email" || c.Type == "email_verified");

        await OidcFlow.SeedEmailProofAsync(factory.Services, userId, email);
        var proven = await IdClaimsAsync();
        proven.Single(c => c.Type == "email").Value.Should().Be(email);
        proven.Single(c => c.Type == "email_verified").Value.Should().BeEquivalentTo("true");

        var shellId = await OidcFlow.SeedUserAsync(factory.Services, "shell@person.test", ownerTenantId: Guid.NewGuid());
        await OidcFlow.SeedEmailProofAsync(factory.Services, shellId, "shell@person.test");
        var shellParked = await OidcFlow.AuthorizeAsync(_protocol, OidcFlow.Query(clientId, OidcFlow.NewVerifier(), scope: "openid email"));
        using var shellComplete = await factory.CreateSessionClient(shellId)
            .PostAsJsonAsync($"connect/authorize/{OidcFlow.Param(shellParked, "request")}/complete", new { consent = true });
        shellComplete.IsSuccessStatusCode.Should().BeFalse("a provisioned shell account never completes OIDC authorize");
    }

    [Fact]
    public async Task LeaveSite_RevokesGrantsAndAccessToken()
    {
        var tenantId = await OidcFlow.SeedUserAsync(factory.Services);
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, tenantId: tenantId);
        var (_, session) = await SignedInUserAsync();
        var verifier = OidcFlow.NewVerifier();
        var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier);
        var accessToken = (await OidcFlow.TokensAsync(_protocol, clientId, code, verifier)).GetProperty("access_token").GetString()!;
        using (var live = await OidcFlow.UserInfoAsync(_protocol, accessToken))
            live.StatusCode.Should().Be(HttpStatusCode.OK);

        using var left = await session.DeleteAsync($"connect/account/memberships/{tenantId}");

        left.IsSuccessStatusCode.Should().BeTrue();
        using var revoked = await OidcFlow.UserInfoAsync(_protocol, accessToken);
        revoked.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // rejoining forces the consent screen: complete without consent is refused
        var again = await OidcFlow.AuthorizeAsync(_protocol, OidcFlow.Query(clientId, OidcFlow.NewVerifier()));
        using var noConsent = await session.PostAsJsonAsync($"connect/authorize/{OidcFlow.Param(again, "request")}/complete", new { consent = false });
        noConsent.IsSuccessStatusCode.Should().BeFalse();
    }

    [Fact]
    public async Task LeaveThenRejoin_DoesNotRestoreTenantRoles()
    {
        var tenantId = await OidcFlow.SeedUserAsync(factory.Services);
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, tenantId: tenantId);
        var (userId, session) = await SignedInUserAsync();
        var tenant = tenantId.ToString("N");
        var user = userId.ToString("N");
        var (_, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, OidcFlow.NewVerifier());

        async Task<TenantMembership> MembershipAsync()
        {
            using var scope = factory.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<IOidcStore>().GetMembershipAsync(tenant, user, CancellationToken.None))!;
        }

        using (var scope = factory.Services.CreateScope())
        {
            var granted = await MembershipAsync();
            granted.Roles = ["owner", "finance_approver"];
            await scope.ServiceProvider.GetRequiredService<IOidcStore>().UpsertMembershipAsync(granted, CancellationToken.None);
        }
        (await MembershipAsync()).Roles.Should().BeEquivalentTo(["owner", "finance_approver"]);

        using var left = await session.DeleteAsync($"connect/account/memberships/{tenantId}");
        left.IsSuccessStatusCode.Should().BeTrue();
        (await MembershipAsync()).Roles.Should().BeEmpty("authority ends when the person leaves");

        await OidcFlow.CodeAsync(_protocol, session, clientId, OidcFlow.NewVerifier());
        var rejoined = await MembershipAsync();
        rejoined.Status.Should().Be("active");
        rejoined.Roles.Should().BeEmpty("rejoining must not resurrect owner or finance_approver");
    }

    [Fact]
    public async Task EndSession_RedirectsOnlyToRegisteredUri()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var (_, session) = await SignedInUserAsync();
        var verifier = OidcFlow.NewVerifier();
        var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier);
        var idToken = (await OidcFlow.TokensAsync(_protocol, clientId, code, verifier)).GetProperty("id_token").GetString()!;

        async Task<Uri?> EndSessionAsync(string postLogout)
        {
            using var response = await _protocol.GetAsync(
                $"connect/endsession?id_token_hint={idToken}&post_logout_redirect_uri={Uri.EscapeDataString(postLogout)}&state=bye");
            return response.Headers.Location;
        }

        var registered = await EndSessionAsync(OidcFlow.PostLogoutUri);
        var unregistered = await EndSessionAsync("https://evil.test/out");

        registered!.ToString().Should().StartWith(OidcTestFactory.FrontendBaseUrl + "/oidc/logout?request=");
        var requestId = OidcFlow.Param(registered, "request");
        using var finish = await _protocol.PostAsync($"connect/endsession/{requestId}/complete", null);
        var onward = new Uri((await finish.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("redirectUri").GetString()!);
        onward.GetLeftPart(UriPartial.Path).Should().Be(OidcFlow.PostLogoutUri);
        OidcFlow.Param(onward, "state").Should().Be("bye");

        (unregistered?.Host ?? "").Should().NotBe("evil.test");
        using var unregisteredFinish = await _protocol.PostAsync($"connect/endsession/{OidcFlow.Param(unregistered!, "request")}/complete", null);
        unregisteredFinish.StatusCode.Should().Be(HttpStatusCode.NoContent, "an unregistered post-logout URI yields no onward link"); 
    }
}
