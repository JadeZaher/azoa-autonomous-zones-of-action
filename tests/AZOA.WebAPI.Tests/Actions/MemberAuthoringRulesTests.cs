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
    [InlineData("\uFF41\uFF44\uFF41", "ada")] // full-width "ada" folds to ASCII and is shown
    [InlineData("azoa", "Community member")]
    [InlineData("A-Z_O-A", "Community member")]
    [InlineData("Official Team", "Community member")]
    [InlineData("node-ADMIN", "Community member")]
    [InlineData("support_desk", "Community member")]
    [InlineData("\uFF41\uFF5A\uFF4F\uFF41", "Community member")] // full-width "azoa" folds to the reserved word
    [InlineData("\u0430zoa", "Community member")] // Cyrillic a: a look-alike, not ASCII after normalization
    [InlineData("\u0430da", "Community member")] // a harmless word, but non-ASCII is never shown
    [InlineData("ada\u200B", "Community member")] // zero-width space
    [InlineData("ada.l", "Community member")]
    [InlineData("ada@example.com", "Community member")]
    [InlineData("  ", "Community member")]
    [InlineData(null, "Community member")]
    public void A_name_that_could_pass_for_the_node_is_not_shown(string? username, string shown)
        => CommunityMetadataKeys.DisplayName(username).Should().Be(shown);

    [Fact]
    public void Every_step_type_is_classified_explicitly()
    {
        var unclassified = Enum.GetValues<ActionNodeType>().Where(type => !ActionNodeClassifications.IsClassified(type)).ToArray();

        unclassified.Should().BeEmpty("a new step type must say whether it reads, moves value or changes the runner's account");
        ActionNodeClassifications.For((ActionNodeType)9999).Should().Match<ActionNodeClassification>(
            item => item.Kind == ActionNodeEffectKind.AccountAffecting && item.ChangesExistingById,
            "an unknown type is disclosed and treated as changing an existing object");
    }

    [Theory]
    [InlineData(ActionNodeType.HolonUpdate)]
    [InlineData(ActionNodeType.HolonInteract)]
    [InlineData(ActionNodeType.WalletUpdate)]
    [InlineData(ActionNodeType.HolonPropagate)]
    [InlineData(ActionNodeType.LoanRepaymentRecord)]
    public void A_shared_workflow_may_change_an_existing_object_only_when_an_earlier_step_created_it(ActionNodeType changing)
    {
        var literal = Workflow(Node("Change", changing, $"{{\"id\":\"{Guid.NewGuid()}\"}}"));
        var fromInput = Workflow(Node("Change", changing, "{\"id\":{\"$from\":\"input.target\"}}"));
        var fromRead = Workflow(Node("Look", ActionNodeType.HolonGet, "{}"), Node("Change", changing, "{\"id\":{\"$from\":\"upstream.Look.id\"}}"));
        var fromCreate = Workflow(Node("Make", ActionNodeType.HolonCreate, "{}"), Node("Change", changing, "{\"id\":{\"$from\":\"upstream.Make.id\"}}"));

        ActionNodeClassifications.FindUnboundTarget(literal)!.Value.Reason.Should().Contain("existing id");
        ActionNodeClassifications.FindUnboundTarget(fromInput)!.Value.Reason.Should().Contain("outside this run");
        ActionNodeClassifications.FindUnboundTarget(fromRead)!.Value.Reason.Should().Contain("does not create");
        ActionNodeClassifications.FindUnboundTarget(fromCreate).Should().BeNull();
    }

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

    private static ActionNode Node(string name, ActionNodeType type, string config)
        => new() { Id = Guid.NewGuid(), Name = name, NodeType = type, Config = config };

    private static ActionDefinition Workflow(params ActionNode[] nodes)
    {
        for (var index = 0; index < nodes.Length; index++) nodes[index].ExecutionOrder = index;
        return new ActionDefinition { Id = Guid.NewGuid(), Nodes = nodes.ToList() };
    }
}
