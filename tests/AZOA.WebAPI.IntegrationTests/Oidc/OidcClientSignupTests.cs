using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;

namespace AZOA.WebAPI.IntegrationTests.Oidc;

/// <summary>Host where the node-wide registration switch is off: client-scoped signup must still honour it.</summary>
public sealed class OidcSignupClosedNodeFactory : OidcTestFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Registration:Enabled", "false");
    }
}

/// <summary>Account creation exists only inside a pending <c>prompt=create</c> authorize request of a client with <c>allowSignup</c>.</summary>
public sealed class OidcClientSignupTests(OidcTestFactory factory) : IClassFixture<OidcTestFactory>, IAsyncLifetime
{
    private readonly HttpClient _protocol = factory.CreateProtocolClient();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _protocol.Dispose();
        return Task.CompletedTask;
    }

    private static object NewAccount(string tag) => new { username = $"new{tag}", email = $"new{tag}@person.test", password = "Str0ngPassword" };

    private async Task<string> ParkAsync(string clientId, string? prompt)
    {
        var parked = await OidcFlow.AuthorizeAsync(_protocol, OidcFlow.Query(clientId, OidcFlow.NewVerifier(), extra: prompt is null ? null : $"prompt={prompt}"));
        return OidcFlow.Param(parked, "request")!;
    }

    [Fact]
    public async Task Signup_CreatesOneAccountPerPendingRequest_ThatCanThenSignInAndComplete()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, allowSignup: true);
        var requestId = await ParkAsync(clientId, "create");

        using (var described = await _protocol.GetAsync($"connect/authorize/{requestId}"))
            (await described.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("canCreateAccount").GetBoolean().Should().BeTrue();

        using var created = await _protocol.PostAsJsonAsync($"connect/authorize/{requestId}/signup", NewAccount("a"));
        using var second = await _protocol.PostAsJsonAsync($"connect/authorize/{requestId}/signup", NewAccount("b"));

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict, "one pending request may create exactly one account");
    }

    [Fact]
    public async Task Signup_IsRefusedIdenticallyForEveryIneligibleRequest()
    {
        var closedClient = await OidcFlow.SeedClientAsync(factory.Services, allowSignup: false);
        var openClient = await OidcFlow.SeedClientAsync(factory.Services, allowSignup: true);
        var ineligible = new[]
        {
            await ParkAsync(closedClient, "create"),   // the client never opted in
            await ParkAsync(openClient, null),         // no prompt=create
            await ParkAsync(openClient, "login"),      // wrong prompt
            "no-such-request",
        };

        foreach (var requestId in ineligible)
        {
            using var response = await _protocol.PostAsJsonAsync($"connect/authorize/{requestId}/signup", NewAccount("x"));
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, requestId);
        }
    }

    [Fact]
    public async Task Signup_FailedCreationDoesNotSpendTheRequest()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, allowSignup: true);
        var requestId = await ParkAsync(clientId, "create");

        using var tooShort = await _protocol.PostAsJsonAsync($"connect/authorize/{requestId}/signup",
            new { username = "shortpw", email = "shortpw@person.test", password = "x" });
        using var corrected = await _protocol.PostAsJsonAsync($"connect/authorize/{requestId}/signup", NewAccount("c"));

        tooShort.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        corrected.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Signup_DuplicateIdentity_SpendsTheRequestSoRetriesRevealNothing()
    {
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, allowSignup: true);
        var firstRequest = await ParkAsync(clientId, "create");
        var secondRequest = await ParkAsync(clientId, "create");
        using var created = await _protocol.PostAsJsonAsync($"connect/authorize/{firstRequest}/signup", NewAccount("dup"));

        using var taken = await _protocol.PostAsJsonAsync($"connect/authorize/{secondRequest}/signup", NewAccount("dup"));
        using var retry = await _protocol.PostAsJsonAsync($"connect/authorize/{secondRequest}/signup", NewAccount("dup2"));

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        taken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        retry.StatusCode.Should().Be(HttpStatusCode.Conflict, "a failed attempt keeps the claim, so probing identities costs a new authorize request each time");
    }
}

public sealed class OidcClientSignupClosedNodeTests(OidcSignupClosedNodeFactory factory) : IClassFixture<OidcSignupClosedNodeFactory>, IAsyncLifetime
{
    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Signup_HonoursTheNodeWideRegistrationSwitch()
    {
        using var protocol = factory.CreateProtocolClient();
        var clientId = await OidcFlow.SeedClientAsync(factory.Services, allowSignup: true);
        var parked = await OidcFlow.AuthorizeAsync(protocol, OidcFlow.Query(clientId, OidcFlow.NewVerifier(), extra: "prompt=create"));

        using var response = await protocol.PostAsJsonAsync($"connect/authorize/{OidcFlow.Param(parked, "request")}/signup",
            new { username = "closed", email = "closed@person.test", password = "Str0ngPassword" });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
