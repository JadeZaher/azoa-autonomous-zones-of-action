using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Services.Actions;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>Who may complete a step of a run an assistant started through the connector.</summary>
public enum McpStepClass
{
    /// <summary>The assistant-started run executes it.</summary>
    Auto,

    /// <summary>The run parks (<see cref="McpRunPolicy.MemberActionRequired"/>) until the member completes it on the node.</summary>
    Member,
}

/// <summary>The connector's view of the engine's <see cref="ActionStepPolicy"/> (the single source); see Services/McpConnector/AGENTS.md §run-policy.</summary>
public static class McpRunPolicy
{
    public const string MemberActionRequired = ActionStepPolicy.MemberActionRequired;

    public const string NeedsMemberAction = ActionStepPolicy.NeedsMemberAction;

    public static readonly IReadOnlyDictionary<ActionNodeType, McpStepClass> Classes =
        ActionStepPolicy.Classes.ToDictionary(pair => pair.Key, pair => Map(pair.Value));

    public static McpStepClass Classify(ActionNodeType type) => Map(ActionStepPolicy.Classify(type));

    public static string? ConnectorStepRefusal(ActionNodeType kind, string? resolvedConfig) => ActionStepPolicy.ReservedRecordRefusal(kind, resolvedConfig);

    private static McpStepClass Map(ActionStepClass value) => value == ActionStepClass.Auto ? McpStepClass.Auto : McpStepClass.Member;
}
