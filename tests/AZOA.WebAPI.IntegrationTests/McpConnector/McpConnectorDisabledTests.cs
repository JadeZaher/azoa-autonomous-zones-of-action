using System.Net;
using System.Text;
using AZOA.WebAPI.IntegrationTests.Factories;
using AZOA.WebAPI.Services.Admin;
using FluentAssertions;

namespace AZOA.WebAPI.IntegrationTests.McpConnector;

/// <summary>With <c>McpConnector:Enabled</c> off (the default) there is no MCP surface at all: the legacy operator tools are gone and
/// the connector, its metadata and metadata-document clients do not exist. See Mcp/AGENTS.md.</summary>
public class McpConnectorDisabledTests : IntegrationTestBase
{
    public McpConnectorDisabledTests(AZOATestWebApplicationFactory factory) : base(factory) { }

    [Fact]
    public async Task With_the_connector_off_no_one_reaches_an_mcp_endpoint()
    {
        using var op = Factory.CreateClient();
        op.DefaultRequestHeaders.Add(TestAuthHandler.AuthHeaderName, "true");
        op.DefaultRequestHeaders.Add(TestAuthHandler.OperatorHeaderName, "true");
        op.DefaultRequestHeaders.Add(TestAuthHandler.UserHeaderName, NodeOperatorIdentity.UserId.ToString());
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":"1","method":"tools/list"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        (await op.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the legacy operator tools were removed");
        (await Factory.CreateClient().GetAsync(".well-known/oauth-protected-resource")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Factory.CreateClient().GetAsync(".well-known/oauth-authorization-server")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
