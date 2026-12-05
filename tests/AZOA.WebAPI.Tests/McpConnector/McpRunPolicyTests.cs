using Moq;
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
    public void Every_member_step_kind_is_rendered_or_explicitly_not_approvable_here()
    {
        var unaccounted = McpRunPolicy.Classes.Where(pair => pair.Value == McpStepClass.Member).Select(pair => pair.Key)
            .Except(McpStepRenderer.DescribableKinds).Except(McpStepRenderer.NotApprovableHere).ToArray();

        unaccounted.Should().BeEmpty("a member step kind needs a renderer built from its own handler inputs, or must be declared not approvable here");
        McpStepRenderer.DescribableKinds.Intersect(McpStepRenderer.NotApprovableHere).Should().BeEmpty();
    }

    [Fact]
    public void Every_config_property_of_a_rendered_kind_is_rendered_or_declared_irrelevant()
    {
        static IEnumerable<string> Paths(Type type, string prefix, int depth) => type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanWrite)
            .SelectMany(p => depth < 1 && p.PropertyType.Namespace?.StartsWith("AZOA.WebAPI.Models.Requests") == true && p.PropertyType.IsClass
                ? Paths(p.PropertyType, prefix + p.Name + ".", depth + 1)
                : [prefix + p.Name]);

        foreach (var (type, (rendered, irrelevant)) in McpStepRenderer.Coverage)
            Paths(type, "", 0).Except(rendered).Except(irrelevant).Should().BeEmpty($"every property of {type.Name} must be rendered or declared not to affect the action");
    }

    private static McpStepRenderer Renderer(Guid member, out Guid walletId, out Guid otherMember)
    {
        var id = walletId = Guid.NewGuid();
        var other = otherMember = Guid.NewGuid();
        var wallets = new Moq.Mock<AZOA.WebAPI.Interfaces.Managers.IWalletManager>();
        wallets.Setup(m => m.GetAsync(id, member, null)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IWallet>
            { Result = new AZOA.WebAPI.Models.Wallet { Id = id, UserId = member, ChainType = "Simulated", Address = "sim:simulated:abc123", Label = "Savings" } });
        var users = new Moq.Mock<AZOA.WebAPI.Interfaces.Stores.IUserStore>();
        users.Setup(m => m.GetByIdAsync(other, default)).ReturnsAsync(new AZOA.WebAPI.Models.Responses.AZOAResult<AZOA.WebAPI.Interfaces.IUser>
            { Result = new AZOA.WebAPI.Models.User { Id = other, Username = "stranger" } });
        return new McpStepRenderer(wallets.Object, Moq.Mock.Of<AZOA.WebAPI.Interfaces.Managers.IHolonManager>(), users.Object);
    }

    private static string Frozen(ActionNodeType kind, string config)
        => System.Text.Json.JsonSerializer.Serialize(new ActionFrozenNodeInput(1, Guid.NewGuid(), Guid.NewGuid(), kind, Guid.NewGuid(), null,
            System.Text.Json.JsonDocument.Parse(config).RootElement.Clone(), new Dictionary<Guid, ActionNodeExecution>(), new Dictionary<Guid, ActionNodeExecution>()));

    [Fact]
    public async Task Rendered_facts_are_the_values_the_handler_parses()
    {
        var member = Guid.NewGuid();
        var renderer = Renderer(member, out var walletId, out var other);

        var loan = """{"principal":"12000","currencyCode":"USD","currencyKind":"FiatCurrency","name":"Invoice 7"}""";
        AZOA.WebAPI.Services.Actions.ActionNodeConfig.TryDeserialize<LoanOpenNodeConfig>(loan, "LoanOpen", out var parsedLoan, out _).Should().BeTrue();
        var loanFacts = (await renderer.RenderAsync(member, ActionNodeType.LoanOpen, Frozen(ActionNodeType.LoanOpen, loan))).Facts.Select(f => f.Value).ToList();
        loanFacts.Should().Contain([parsedLoan.Principal, parsedLoan.CurrencyCode, parsedLoan.CurrencyKind!, parsedLoan.Name!]);

        var transfer = System.Text.Json.JsonSerializer.Serialize(new { nftId = Guid.NewGuid(), request = new { targetUserId = other, walletId, memo = "m1" } });
        AZOA.WebAPI.Services.Actions.ActionNodeConfig.TryDeserialize<TransferNodeConfig>(transfer, "Transfer", out var parsedTransfer, out _).Should().BeTrue();
        var rendered = await renderer.RenderAsync(member, ActionNodeType.Transfer, Frozen(ActionNodeType.Transfer, transfer));
        rendered.Approvable.Should().BeTrue();
        string.Join("|", rendered.Facts.Select(f => f.Value)).Should().Contain(parsedTransfer.NftId.ToString()).And.Contain("stranger (not you)")
            .And.Contain("sim:simulated:abc123").And.Contain(parsedTransfer.Request.Memo!);

        var delete = $$"""{"id":"{{walletId}}"}""";
        (await renderer.RenderAsync(member, ActionNodeType.WalletDelete, Frozen(ActionNodeType.WalletDelete, delete))).Facts.Select(f => f.Value)
            .Should().Contain("sim:simulated:abc123");
    }

    [Theory]
    [InlineData("""{"principal":"100","Principal":"999999","currencyCode":"USD"}""")]
    [InlineData("""{"principal":"100","currencyCode":"USD","surprise":"x"}""")]
    public async Task A_config_with_a_repeated_or_unknown_property_is_not_approvable_and_not_publishable(string config)
    {
        var member = Guid.NewGuid();
        var rendered = await Renderer(member, out _, out _).RenderAsync(member, ActionNodeType.LoanOpen, Frozen(ActionNodeType.LoanOpen, config));

        rendered.Approvable.Should().BeFalse();
        AZOA.WebAPI.Services.Actions.ActionNodeConfigRegistry.Validate(ActionNodeType.LoanOpen, config).Should().NotBeNull();
    }

    [Fact]
    public async Task Refund_is_not_approvable_until_it_has_a_renderer_of_its_own()
    {
        var member = Guid.NewGuid();
        var renderer = Renderer(member, out var walletId, out var other);
        var refund = System.Text.Json.JsonSerializer.Serialize(new { nftId = Guid.NewGuid(), request = new { targetUserId = other, walletId } });

        (await renderer.RenderAsync(member, ActionNodeType.Refund, Frozen(ActionNodeType.Refund, refund))).Approvable.Should().BeFalse();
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
