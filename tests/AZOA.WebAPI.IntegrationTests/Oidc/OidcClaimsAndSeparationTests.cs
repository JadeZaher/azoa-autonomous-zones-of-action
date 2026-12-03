using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AZOA.WebAPI.Services.Oidc;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace AZOA.WebAPI.IntegrationTests.Oidc;

/// <summary>Token separation and freshness rules, driven through the real HS256 bearer pipeline (<c>OnTokenValidated</c>).</summary>
public sealed class OidcTokenSeparationTests(OidcRealBearerFactory factory) : IClassFixture<OidcRealBearerFactory>, IAsyncLifetime
{
    private readonly HttpClient _protocol = factory.CreateProtocolClient();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _protocol.Dispose();
        return Task.CompletedTask;
    }

    private async Task<(Guid UserId, HttpClient Session)> LoggedInAsync(DateTimeOffset? authTime = null, string tokenUse = "login")
    {
        var userId = await OidcFlow.SeedUserAsync(factory.Services);
        return (userId, factory.CreateBearerClient(OidcRealBearerFactory.MintJwt(userId, authTime ?? DateTimeOffset.UtcNow, tokenUse)));
    }

    [Fact]
    public async Task TokenSeparation_LoginJwtRejectedByUserInfo()
    {
        var userId = await OidcFlow.SeedUserAsync(factory.Services);
        var loginJwt = OidcRealBearerFactory.MintJwt(userId, DateTimeOffset.UtcNow);

        using var response = await OidcFlow.UserInfoAsync(_protocol, loginJwt);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TokenSeparation_OidcAccessTokenRejectedByFirstPartyRoutes()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var (_, session) = await LoggedInAsync();
        var verifier = OidcFlow.NewVerifier();
        var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier);
        var tokens = await OidcFlow.TokensAsync(_protocol, clientId, code, verifier);

        foreach (var token in new[] { tokens.GetProperty("access_token").GetString()!, tokens.GetProperty("id_token").GetString()! })
        {
            using var client = factory.CreateBearerClient(token);
            using var firstPartyRoute = await client.GetAsync("connect/account/memberships");
            using var ordinaryAuthorizedRoute = await client.GetAsync("api/user/consent");
            firstPartyRoute.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            ordinaryAuthorizedRoute.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task PromptLogin_RequiresFreshAuthTime()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        // The session is minted AFTER the request is parked: auth_time is whole seconds and the server
        // compares it with the request's creation second, so a session minted first can land one second early.
        async Task<HttpResponseMessage> CompleteAsync(DateTimeOffset? authTime)
        {
            var parked = await OidcFlow.AuthorizeAsync(_protocol, OidcFlow.Query(clientId, OidcFlow.NewVerifier(), extra: "prompt=login"));
            var (_, session) = await LoggedInAsync(authTime);
            return await session.PostAsJsonAsync($"connect/authorize/{OidcFlow.Param(parked, "request")}/complete", new { consent = true });
        }

        using var staleResponse = await CompleteAsync(DateTimeOffset.UtcNow.AddHours(-2));
        using var freshResponse = await CompleteAsync(null);

        staleResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a session older than the request cannot satisfy prompt=login");
        (await staleResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("reauthentication_required");
        freshResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Complete_RefusedForChildToken()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var (_, child) = await LoggedInAsync(tokenUse: "child");
        var parked = await OidcFlow.AuthorizeAsync(_protocol, OidcFlow.Query(clientId, OidcFlow.NewVerifier()));

        using var response = await child.PostAsJsonAsync($"connect/authorize/{OidcFlow.Param(parked, "request")}/complete", new { consent = true });

        response.IsSuccessStatusCode.Should().BeFalse("tenant child credentials never complete a person's authorize");
    }
}

/// <summary>Signing-key lifecycle: operator rotation, overlap window, and what the public JWKS exposes.</summary>
public sealed class OidcKeyRotationTests(OidcTestFactory factory) : IClassFixture<OidcTestFactory>, IAsyncLifetime
{
    private readonly HttpClient _protocol = factory.CreateProtocolClient();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _protocol.Dispose();
        return Task.CompletedTask;
    }

    private async Task<string> IdTokenAsync(string clientId, HttpClient session)
    {
        var verifier = OidcFlow.NewVerifier();
        var (code, _) = await OidcFlow.CodeAsync(_protocol, session, clientId, verifier);
        return (await OidcFlow.TokensAsync(_protocol, clientId, code, verifier)).GetProperty("id_token").GetString()!;
    }

    [Fact]
    public async Task KeyRotation_NewTokensUseNewKid_OldTokensStillVerifyUntilRetire()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services);
        var session = factory.CreateSessionClient(await OidcFlow.SeedUserAsync(factory.Services));
        var before = await IdTokenAsync(clientId, session);

        using var operatorClient = factory.CreateOperatorClient();
        using var rotated = await operatorClient.PostAsync("api/admin/oidc/keys/rotate", null);
        var after = await IdTokenAsync(clientId, session);

        rotated.IsSuccessStatusCode.Should().BeTrue(await rotated.Content.ReadAsStringAsync());
        OidcFlow.Read(after).Header.Kid.Should().NotBe(OidcFlow.Read(before).Header.Kid);
        await OidcFlow.ValidateAgainstJwksAsync(_protocol, before, clientId);   // retiring key stays published through the overlap
        await OidcFlow.ValidateAgainstJwksAsync(_protocol, after, clientId);
    }

    [Fact]
    public async Task Jwks_ContainsNoPrivateMaterial()
    {
        // Key publication by the boot worker is asserted in OidcBootKeysTests; here the keys are forced so the shape check never races it.
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IOidcSigningKeyService>().EnsureKeysAsync(CancellationToken.None);
        using var response = await _protocol.GetAsync(".well-known/jwks.json");
        var keys = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("keys").EnumerateArray().ToList();

        keys.Should().NotBeEmpty();
        foreach (var key in keys)
        {
            key.GetProperty("kty").GetString().Should().Be("EC");
            key.GetProperty("crv").GetString().Should().Be("P-256");
            key.TryGetProperty("d", out _).Should().BeFalse("the private scalar must never be served");
        }
    }
}

/// <summary>The real boot worker (no manual EnsureKeysAsync) publishes signing keys; its own fixture so no other test can have created them.</summary>
public sealed class OidcBootKeysTests(OidcTestFactory factory) : IClassFixture<OidcTestFactory>
{
    [Fact]
    public async Task BootWorker_PublishesSigningKeys()
    {
        using var protocol = factory.CreateProtocolClient();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var count = 0;
        while (count == 0 && DateTime.UtcNow < deadline)
        {
            using var response = await protocol.GetAsync(".well-known/jwks.json");
            count = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("keys").GetArrayLength();
            if (count == 0) await Task.Delay(250);
        }
        count.Should().BeGreaterThan(0, "OidcKeyRotationWorker creates the first keys at boot");
    }
}
