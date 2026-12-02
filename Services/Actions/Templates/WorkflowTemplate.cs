using AZOA.WebAPI.Models.Actions;

namespace AZOA.WebAPI.Services.Actions.Templates;

/// <summary>How much of the engine a built-in template exercises; shown on the gallery card.</summary>
public enum WorkflowComplexity { Starter, Intermediate, Advanced }

/// <summary>Something the member needs before the template can run; the gallery states it and offers the fix.</summary>
public enum WorkflowNeed { Wallet }

/// <summary>A pause written into a step's settings: wait for a person, for an outside signal, or for time.</summary>
public sealed record WorkflowWait(string Mode, string? GateId = null, int? ResumeInSeconds = null)
{
    public const string Manual = "manual";
    public const string Signal = "gated";
    public const string Timer = "timer";
}

/// <summary>The financial fact a succeeded step records; shown in the run's event list with the Test tag.</summary>
public sealed record WorkflowStepEvent(string Text, string? From = null, string? To = null, string? Amount = null);

/// <summary>One step: a node plus the plain-word description the builder shows beside it.</summary>
public sealed record WorkflowTemplateStep(
    string Key,
    ActionNodeType NodeType,
    string Label,
    string Does,
    string Reads,
    string Makes,
    IReadOnlyDictionary<string, object?> Config,
    string? WaitsFor = null,
    WorkflowWait? Wait = null,
    WorkflowStepEvent? Event = null,
    bool IsEntry = false,
    bool IsTerminal = false);

/// <summary>A connection; <see cref="ActionEdgeType.OnFailure"/> is the recovery arm taken when the source step fails.</summary>
public sealed record WorkflowTemplateEdge(string From, string To, ActionEdgeType Type = ActionEdgeType.Control, string? Condition = null);

/// <summary>A ready-made workflow: the graph, how to read it, and which rules it demonstrates.</summary>
public sealed record WorkflowTemplate(
    string Id,
    string Name,
    string Outcome,
    WorkflowComplexity Complexity,
    IReadOnlyList<WorkflowNeed> Needs,
    string Situation,
    IReadOnlyList<string> FinancialEvents,
    IReadOnlyList<string> Adapt,
    IReadOnlyList<string> Rules,
    string? Limits,
    IReadOnlyList<WorkflowTemplateStep> Steps,
    IReadOnlyList<WorkflowTemplateEdge> Edges,
    string? Unavailable = null);
