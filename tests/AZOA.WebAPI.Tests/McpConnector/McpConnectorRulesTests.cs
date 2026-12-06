using AZOA.WebAPI.Mcp;
using AZOA.WebAPI.Services.McpConnector;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.McpConnector;

/// <summary>Connector-only rules: client display names and what the connector serves.</summary>
public sealed class McpConnectorRulesTests
{
    [Fact]
    public void Client_names_lose_bidi_and_zero_width_characters_and_are_capped()
        => McpClientRules.CleanName("Cla‮ude​" + new string('x', 100)).Should().NotContain("‮").And.NotContain("​").And.HaveLength(60);

    [Fact]
    public void Client_names_keep_their_hyphens_and_words_so_every_screen_shows_the_same_name()
        => McpClientRules.CleanName("zz-validation MCP client").Should().Be("zz-validation MCP client");

    [Fact]
    public void The_connector_serves_no_operator_material()
    {
        var library = new McpSkillLibrary();
        var served = library.Skills.Select(skill => skill.Uri + skill.Text).Concat(library.Prompts.Select(prompt => prompt.Text)).Append(library.Instructions);
        var resources = typeof(McpSkillLibrary).Assembly.GetManifestResourceNames();

        resources.Should().NotContain(name => name.Contains("node-operations") || name.Contains("azoa-node-operator"));
        served.Should().NotContain(text => text.Contains("azoa-node-operator") || text.Contains("node-operations"));
    }
}
