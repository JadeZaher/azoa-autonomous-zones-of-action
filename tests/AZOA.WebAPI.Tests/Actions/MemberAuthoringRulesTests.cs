using AZOA.WebAPI.Interfaces.ActionExecution;
using AZOA.WebAPI.Interfaces.Actions;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions;
using FluentAssertions;
using Moq;

namespace AZOA.WebAPI.Tests.Actions;

/// <summary>Pure rules behind member authoring: the author name shown next to a community workflow, and the runner-account disclosure.</summary>
public sealed class MemberAuthoringRulesTests
{
    [Theory]
    [InlineData("ada", "ada")]
    [InlineData("Grace Hopper", "Grace Hopper")]
    [InlineData("azoa", "Community member")]
    [InlineData("A-Z_O.A", "Community member")]
    [InlineData("Official Team", "Community member")]
    [InlineData("node-ADMIN", "Community member")]
    [InlineData("support_desk", "Community member")]
    [InlineData("ada@example.com", "Community member")]
    [InlineData("  ", "Community member")]
    [InlineData(null, "Community member")]
    public void A_name_that_could_pass_for_the_node_is_not_shown(string? username, string shown)
        => CommunityMetadataKeys.DisplayName(username).Should().Be(shown);

    [Fact]
    public void The_runner_account_disclosure_lists_every_step_that_acts_on_the_runner_in_run_order()
    {
        var registry = new Mock<IActionNodeHandlerRegistry>();
        var handler = new Mock<IActionNodeHandler>();
        handler.SetupGet(item => item.RequiresChainCapability).Returns(false);
        var resolved = handler.Object;
        registry.Setup(item => item.TryGet(It.IsAny<ActionNodeType>(), out resolved)).Returns(true);
        var action = new ActionDefinition
        {
            Id = Guid.NewGuid(),
            Nodes =
            [
                Node("Make A", ActionNodeType.HolonCreate, 0), Node("Make B", ActionNodeType.HolonCreate, 1),
                Node("Remove", ActionNodeType.WalletDelete, 2), Node("Read", ActionNodeType.HolonGet, 3),
            ],
        };

        var manifest = ActionEconomicManifestBuilder.Build(action, registry.Object, "hash");

        manifest.HasAccountEffects.Should().BeTrue();
        manifest.HasEconomicNodes.Should().BeFalse();
        manifest.AccountEffects.Select(effect => effect.NodeName).Should().Equal("Make A", "Make B", "Remove");
        manifest.AccountEffectsSummary.Should().Be("will create 2 records, delete 1 wallet entry");
    }

    private static ActionNode Node(string name, ActionNodeType type, int order)
        => new() { Id = Guid.NewGuid(), Name = name, NodeType = type, ExecutionOrder = order };
}
