using System.Text.Json;
using System.Text.RegularExpressions;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Actions.Templates;
using Xunit;
using ActionEntity = AZOA.WebAPI.Models.Actions.ActionDefinition;

namespace AZOA.WebAPI.Tests.Actions.Templates;

/// <summary>
/// Every built-in template passes the real publish validators, and the builder's rules reference
/// (frontend workflow-rules.json) matches what those validators actually say.
/// See Services/Actions/Templates/AGENTS.md.
/// </summary>
public class WorkflowTemplateTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly JsonElement[] Rules = LoadRules();

    public static IEnumerable<object[]> TemplateIds() => WorkflowTemplateCatalog.All.Select(t => new object[] { t.Id });

    // ── Templates pass the real publish gate ────────────────────────────────

    [Theory]
    [MemberData(nameof(TemplateIds))]
    public void Template_PassesEveryPublishValidator(string templateId)
    {
        var action = WorkflowTemplateBuilder.Build(WorkflowTemplateCatalog.All.Single(t => t.Id == templateId));

        Assert.Empty(PublishMessages(action));
    }

    [Fact]
    public void Templates_HaveStableIds_UniqueIds_AndKnownRules()
    {
        var ruleIds = Rules.Select(r => r.GetProperty("id").GetString()!).ToHashSet();
        Assert.Equal(WorkflowTemplateCatalog.All.Count, WorkflowTemplateCatalog.All.Select(t => t.Id).Distinct().Count());
        foreach (var template in WorkflowTemplateCatalog.All)
        {
            Assert.Equal(WorkflowTemplateBuilder.Build(template).Id, WorkflowTemplateBuilder.Build(template).Id);
            Assert.All(template.Rules, id => Assert.Contains(id, ruleIds));
            var guide = JsonDocument.Parse(WorkflowTemplateBuilder.Build(template).Metadata[WorkflowTemplateCatalog.MetadataGuide]).RootElement;
            Assert.Equal(template.Steps.Count, guide.GetProperty("steps").EnumerateObject().Count());
        }
    }

    // ── The rules panel cannot drift from the validators ────────────────────

    [Fact]
    public void RulesReference_ListsExactlyTheEnforcedRules()
    {
        var published = Rules.Where(r => r.GetProperty("kind").GetString() == "publish").Select(r => r.GetProperty("id").GetString()!).ToHashSet();
        Assert.Equal(BrokenGraphs.Keys.ToHashSet(), published);
    }

    [Theory]
    [MemberData(nameof(PublishRuleIds))]
    public void PublishRule_MatchesWhatTheRealValidatorSays(string ruleId)
    {
        var rule = Rules.Single(r => r.GetProperty("id").GetString() == ruleId);
        var pattern = new Regex(rule.GetProperty("pattern").GetString()!);

        var messages = PublishMessages(BrokenGraphs[ruleId]());

        if (ruleId == "not-enabled-steps" && NotEnabledActionNodeTypes.All.Count == 0)
        {
            Assert.Empty(messages);
            Assert.Matches(pattern, NotEnabledActionNodeTypes.RefusalMessage(ActionNodeType.GovernanceVote));
        }
        else
        {
            Assert.Contains(messages, message => pattern.IsMatch(message));
        }
        Assert.Matches(pattern, rule.GetProperty("sample").GetString()!);
    }

    [Theory]
    [MemberData(nameof(AllRuleIds))]
    public void EveryRule_IsBackedBySourceThatStillSaysIt(string ruleId)
    {
        var rule = Rules.Single(r => r.GetProperty("id").GetString() == ruleId);
        var source = File.ReadAllText(Path.Combine(RepoRoot, rule.GetProperty("source").GetString()!));

        Assert.Contains(rule.GetProperty("fragment").GetString()!, source);
    }

    public static IEnumerable<object[]> PublishRuleIds() => BrokenGraphs.Keys.Select(id => new object[] { id });
    public static IEnumerable<object[]> AllRuleIds() => Rules.Select(r => new object[] { r.GetProperty("id").GetString()! });

    // ── Deliberately broken graphs, one per publish rule ────────────────────

    private static readonly Dictionary<string, Func<ActionEntity>> BrokenGraphs = new()
    {
        ["has-steps"] = () => Graph([], []),
        ["no-cycles"] = () => Graph([N("A", entry: true), N("B", terminal: true)], [E("A", "B"), E("B", "A")]),
        ["entry-marked"] = () => Graph([N("A"), N("B", terminal: true)], [E("A", "B")]),
        ["terminal-marked"] = () => Graph([N("A", entry: true), N("B")], [E("A", "B")]),
        ["all-reachable"] = () => Graph([N("A", entry: true, terminal: true), N("X"), N("C", terminal: true)], [E("X", "C")]),
        ["single-next-step"] = () => Graph([N("A", entry: true), N("B", terminal: true), N("C", terminal: true)], [E("A", "B"), E("A", "C")]),
        ["single-failure-arm"] = () => Graph([N("A", entry: true), N("B", terminal: true), N("C", terminal: true)],
            [E("A", "B", ActionEdgeType.OnFailure), E("A", "C", ActionEdgeType.OnFailure)]),
        ["valid-connections"] = () => { var g = Graph([N("A", entry: true, terminal: true)], []); g.Edges.Add(new() { Id = Guid.NewGuid(), SourceNodeId = g.Nodes[0].Id, TargetNodeId = Guid.NewGuid() }); return g; },
        ["unique-names"] = () => Graph([N("A", entry: true), N("A", terminal: true)], [E("A", "A", pick: (0, 1))]),
        ["inputs-from-earlier-steps"] = () => Graph(
            [N("A", ActionNodeType.LoanOpen, entry: true), N("B", ActionNodeType.LoanBalance), N("C", ActionNodeType.LoanBalance, """{"loanHolonId":{"$from":"upstream.A.loanId"}}""", terminal: true)],
            [E("A", "B"), E("B", "C")]),
        ["step-settings-valid"] = () => Graph([N("A", ActionNodeType.LoanOpen, """{"bogus":1}""", entry: true, terminal: true)], []),
        ["size-limit"] = () => Graph(Enumerable.Range(0, 1001).Select(i => N($"S{i}", entry: i == 0, terminal: i == 1000)).ToList(), []),
        ["lifecycle-transitions"] = () => { var g = Graph([N("A", entry: true), N("B", terminal: true)], [E("A", "B")]); g.Edges[0].Condition = "phase:DRAFT->FUNDED"; return g; },
        ["not-enabled-steps"] = () => Graph([N("A", NotEnabledActionNodeTypes.All.FirstOrDefault(ActionNodeType.GovernanceVote), entry: true, terminal: true)], []),
    };

    // ── Helpers: the same four checks ActionManager.ValidatePublishGraph runs ─

    private static List<string> PublishMessages(ActionEntity action)
    {
        var messages = new List<string>();
        foreach (var node in action.Nodes.Where(n => NotEnabledActionNodeTypes.IsBlocked(n.NodeType)))
            messages.Add(NotEnabledActionNodeTypes.RefusalMessage(node.NodeType));
        messages.AddRange(new ActionDagValidator().Validate(action, fanOutAsError: true).Errors);
        messages.AddRange(new ActionTransitionValidator().Validate(action).Errors);
        var allNames = action.Nodes.Select(n => n.Name).ToHashSet();
        foreach (var node in action.Nodes)
        {
            var upstream = action.Edges.Where(e => e.TargetNodeId == node.Id)
                .Select(e => action.Nodes.FirstOrDefault(n => n.Id == e.SourceNodeId)?.Name).OfType<string>().ToHashSet();
            var error = ActionNodeConfigRegistry.Validate(node.NodeType, node.Config, upstream, allNames);
            if (error is not null) messages.Add($"Node '{node.Name}' ({node.NodeType}): {error}");
        }
        messages.AddRange(new ActionDagExecutabilityValidator().Validate(action).Errors);
        return messages;
    }

    private static ActionNode N(string name, ActionNodeType type = ActionNodeType.Condition, string config = "{}", bool entry = false, bool terminal = false)
        => new() { Id = Guid.NewGuid(), Name = name, NodeType = type, Config = config, IsEntry = entry, IsTerminal = terminal };

    private static ActionEdge E(string from, string to, ActionEdgeType type = ActionEdgeType.Control, (int, int)? pick = null)
        => new() { Id = Guid.NewGuid(), EdgeType = type, SourceNodeId = Guid.Empty, TargetNodeId = Guid.Empty, Condition = $"{from}>{to}|{pick}" };

    /// <summary>Edges are authored by node name; this resolves them to ids (and clears the placeholder condition).</summary>
    private static ActionEntity Graph(List<ActionNode> nodes, List<ActionEdge> edges)
    {
        foreach (var edge in edges)
        {
            var parts = edge.Condition!.Split('|')[0].Split('>');
            edge.SourceNodeId = (parts[0] == parts[1] && nodes.Count >= 2 ? nodes[0] : nodes.First(n => n.Name == parts[0])).Id;
            edge.TargetNodeId = (parts[0] == parts[1] && nodes.Count >= 2 ? nodes[1] : nodes.First(n => n.Name == parts[1])).Id;
            edge.Condition = null;
        }
        return new ActionEntity { Id = Guid.NewGuid(), Name = "broken", Nodes = nodes, Edges = edges };
    }

    private static JsonElement[] LoadRules()
    {
        var path = Path.Combine(FindRepoRoot(), "frontend", "src", "components", "action-builder", "workflow-rules.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("rules").EnumerateArray().Select(r => r.Clone()).ToArray();
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AZOA.WebAPI.csproj"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repo root not found.");
    }
}
