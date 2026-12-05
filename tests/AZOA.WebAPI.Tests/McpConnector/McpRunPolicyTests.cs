using AZOA.WebAPI.Mcp;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.McpConnector;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.McpConnector;

/// <summary>The connector's step classification and what it serves; see Services/McpConnector/AGENTS.md §run-policy.</summary>
public sealed class McpRunPolicyTests
{
    [Fact]
    public void Every_step_kind_is_classified_explicitly()
    {
        var unclassified = Enum.GetValues<ActionNodeType>().Where(kind => !McpRunPolicy.Classes.ContainsKey(kind)).ToArray();

        unclassified.Should().BeEmpty("a new step kind must be classified auto or member in McpRunPolicy.Classes (an unclassified kind parks as member)");
    }

    [Theory]
    [InlineData(ActionNodeType.WalletDelete)]
    [InlineData(ActionNodeType.WalletCreate)]
    [InlineData(ActionNodeType.WalletSetDefault)]
    [InlineData(ActionNodeType.GovernanceVote)]
    [InlineData(ActionNodeType.LoanOpen)]
    [InlineData(ActionNodeType.HolonDelete)]
    [InlineData(ActionNodeType.HolonMoveSubtree)]
    [InlineData(ActionNodeType.Transfer)]
    public void Profile_changing_and_signing_steps_wait_for_the_member(ActionNodeType kind)
        => McpRunPolicy.Classify(kind).Should().Be(McpStepClass.Member);

    [Fact]
    public void Every_member_step_kind_has_a_node_authored_renderer()
    {
        var undescribed = McpRunPolicy.Classes.Where(pair => pair.Value == McpStepClass.Member).Select(pair => pair.Key)
            .Except(McpStepRenderer.DescribableKinds).ToArray();

        undescribed.Should().BeEmpty("a member step the node cannot describe could only be approved blind");
    }

    [Fact]
    public async Task A_kind_without_a_renderer_is_not_approvable()
    {
        var renderer = new McpStepRenderer(Moq.Mock.Of<AZOA.WebAPI.Interfaces.Managers.IWalletManager>(),
            Moq.Mock.Of<AZOA.WebAPI.Interfaces.Managers.IHolonManager>(), Moq.Mock.Of<AZOA.WebAPI.Interfaces.Stores.IUserStore>());
        var frozen = System.Text.Json.JsonSerializer.Serialize(new ActionFrozenNodeInput(1, Guid.NewGuid(), Guid.NewGuid(), ActionNodeType.Condition,
            Guid.NewGuid(), null, System.Text.Json.JsonDocument.Parse("{}").RootElement, new Dictionary<Guid, ActionNodeExecution>(), new Dictionary<Guid, ActionNodeExecution>()));

        var rendered = await renderer.RenderAsync(Guid.NewGuid(), ActionNodeType.Condition, frozen);

        rendered.Approvable.Should().BeFalse();
        rendered.Title.Should().Be("This step cannot be described, so it cannot be approved here");
    }

    [Fact]
    public void Client_names_lose_bidi_and_zero_width_characters_and_are_capped()
        => McpClientRules.CleanName("Cla‮ude​" + new string('x', 100)).Should().NotContain("‮").And.NotContain("​").And.HaveLength(60);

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
