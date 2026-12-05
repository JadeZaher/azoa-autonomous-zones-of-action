using System.Net;
using System.Web;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Controllers;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.IntegrationTests.PlatformInvitations;

/// <summary>The invite token enters the encrypted OAuth state only through the POST form body; see Services/PlatformInvitations/AGENTS.md §token-logging.</summary>
public class OAuthInviteStartTests : IntegrationTestBase
{
    private readonly AZOATestWebApplicationFactory _factory;

    public OAuthInviteStartTests(AZOATestWebApplicationFactory factory) : base(factory) => _factory = factory;

    private WebApplicationFactory<Program> GoogleNode()
        => _factory.WithWebHostBuilder(host =>
        {
            host.UseSetting("Registration:Mode", "InviteOnly");
            host.UseSetting("Auth:Google:Enabled", "true");
            host.UseSetting("Auth:Google:ClientId", "test-client");
            host.UseSetting("Auth:Google:ClientSecret", "test-secret");
            host.UseSetting("Auth:FrontendBaseUrl", "https://app.invites.test");
        });

    private static AuthenticationProperties StateOf(WebApplicationFactory<Program> host, HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var state = HttpUtility.ParseQueryString(response.Headers.Location!.Query)["state"];
        state.Should().NotBeNullOrEmpty();
        var options = host.Services.GetRequiredService<IOptionsMonitor<GoogleOptions>>().Get("google");
        return options.StateDataFormat.Unprotect(state)!;
    }

    [Fact]
    public async Task Post_start_carries_the_invite_token_in_state_and_get_start_ignores_a_query_token()
    {
        using var host = GoogleNode();
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var post = await client.PostAsync("auth/oauth/google/start", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["inviteToken"] = "invite-token-for-state",
            ["returnTo"] = "/dashboard",
        }));
        var posted = StateOf(host, post);
        posted.Items[ExternalAuthController.ItemInviteToken].Should().Be("invite-token-for-state");
        posted.Items[ExternalAuthController.ItemReturnTo].Should().Be("/dashboard");
        post.Headers.Location!.ToString().Should().NotContain("invite-token-for-state");

        var get = await client.GetAsync("auth/oauth/google/start?inviteToken=invite-token-for-state");
        StateOf(host, get).Items.Should().NotContainKey(ExternalAuthController.ItemInviteToken);
    }
}
