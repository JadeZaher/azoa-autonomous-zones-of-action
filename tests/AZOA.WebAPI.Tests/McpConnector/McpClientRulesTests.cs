using System.Net;
using System.Net.Http;
using AZOA.WebAPI.Services.McpConnector;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.McpConnector;

/// <summary>Pure rules behind the connector's client handling: which addresses a metadata fetch may reach, which client ids and
/// redirect URIs are acceptable. See Services/McpConnector/AGENTS.md §client-metadata.</summary>
public sealed class McpClientRulesTests
{
    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("64:ff9b::a00:1", false)]
    [InlineData("2002:a00:1::", false)]
    public void Only_public_unicast_addresses_may_be_fetched(string address, bool allowed)
        => McpOutboundAddressGuard.IsPublic(IPAddress.Parse(address)).Should().Be(allowed);

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    public async Task A_host_that_resolves_to_loopback_is_refused_before_any_connection(string host)
    {
        var resolve = async () => await McpOutboundAddressGuard.ResolvePublicAsync(host, CancellationToken.None);

        await resolve.Should().ThrowAsync<HttpRequestException>().WithMessage("*non-public*");
    }

    [Theory]
    [InlineData("https://claude.ai/oauth/mcp-oauth-client-metadata", true)]
    [InlineData("https://example.com/", false)]
    [InlineData("http://example.com/client.json", false)]
    [InlineData("https://example.com/client.json#frag", false)]
    [InlineData("https://user@example.com/client.json", false)]
    [InlineData("https://example.com/client.json?x=1", false)]
    [InlineData("https://example.com/a/../client.json", false)]
    [InlineData("https://EXAMPLE.com/client.json", false)]
    [InlineData("c_registered123", false)]
    public void A_client_id_is_a_metadata_document_only_when_it_is_a_canonical_https_url_with_a_path(string clientId, bool expected)
        => McpClientRules.IsMetadataDocumentUrl(clientId, out _).Should().Be(expected);

    [Theory]
    [InlineData("https://claude.ai/api/mcp/auth_callback", true)]
    [InlineData("https://claude.ai/api/mcp/auth_callback/", false)]
    [InlineData("https://claude.ai/api/mcp/other", false)]
    [InlineData("http://127.0.0.1:53682/callback", true)]
    [InlineData("http://127.0.0.1/callback", true)]
    [InlineData("http://localhost:9000/callback", true)]
    [InlineData("http://127.0.0.1:53682/other", false)]
    [InlineData("http://192.168.0.2:53682/callback", false)]
    [InlineData("http://claude.ai/api/mcp/auth_callback", false)]
    [InlineData("https://claude.ai/api/mcp/auth_callback#x", false)]
    public void Redirects_match_exactly_except_for_the_loopback_port(string requested, bool expected)
        => McpClientRules.RedirectMatches(["https://claude.ai/api/mcp/auth_callback", "http://127.0.0.1/callback", "http://localhost/callback"], requested)
            .Should().Be(expected);
}
