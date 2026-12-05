using System.Net;
using System.Net.Http.Json;
using System.Text;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Admin;
using FluentAssertions;

namespace AZOA.WebAPI.IntegrationTests.Mcp;

/// <summary>The legacy <c>/mcp</c> endpoint is Operator-only pending the public connector (docs/node-operations/known-gaps.md).</summary>
public class McpOperatorOnlyTests : IntegrationTestBase
{
    public McpOperatorOnlyTests(AZOATestWebApplicationFactory factory) : base(factory) { }

    private static StringContent ToolsList()
        => new("""{"jsonrpc":"2.0","id":"1","method":"tools/list"}""", Encoding.UTF8, "application/json");

    private async Task<HttpStatusCode> PostAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = ToolsList() };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task Only_an_operator_principal_reaches_mcp()
    {
        using var anonymous = Factory.CreateClient();
        (await PostAsync(anonymous)).Should().Be(HttpStatusCode.Unauthorized);

        var member = await SeedUserAsync();
        using var memberClient = Factory.CreateAuthenticatedClientForUser(member.Id, AzoaDappRoles.User);
        (await PostAsync(memberClient)).Should().Be(HttpStatusCode.Forbidden, "a member login JWT is not an operator");

        await Factory.GrantStoredRoleAsync(member.Id, AzoaDappRoles.Developer);
        using var developerClient = Factory.CreateAuthenticatedClientForUser(member.Id, AzoaDappRoles.Developer);
        var minted = await developerClient.PostAsJsonAsync("api/apikey", new CreateApiKeyRequest { Name = "mcp-probe", Scopes = AzoaScopes.DappDevelop }, JsonOptions);
        minted.StatusCode.Should().Be(HttpStatusCode.OK, await minted.Content.ReadAsStringAsync());
        var key = (await minted.Content.ReadFromJsonAsync<AZOAResult<CreateApiKeyResponse>>(JsonOptions))!.Result!.Key;
        using var keyClient = Factory.CreateClient();
        keyClient.DefaultRequestHeaders.Add("X-Api-Key", key);
        (await PostAsync(keyClient)).Should().Be(HttpStatusCode.Forbidden, "an API key can never be an operator");

        using var op = Factory.CreateClient();
        op.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        op.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        op.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, NodeOperatorIdentity.UserId.ToString());
        (await PostAsync(op)).Should().NotBe(HttpStatusCode.Unauthorized).And.NotBe(HttpStatusCode.Forbidden);
    }
}
