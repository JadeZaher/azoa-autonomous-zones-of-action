
namespace AZOA.WebAPI.Services.Actions;

/// <summary>
/// Config-bound per-(user, action) run-start quota (marketplace treasury-drain guard).
/// See Managers/AGENTS.md §action-run-quota. Read from the <c>ActionDefinition</c> config section.
/// </summary>
public sealed class ActionRunQuotaOptions
{
    /// <summary>Config section root for action-level knobs.</summary>
    public const string SectionName = "ActionDefinition";

    /// <summary>
    /// Max concurrent/recent NON-terminal runs a NON-owner may hold for a single action.
    /// A new marketplace run-start is rejected when the runner already holds this many
    /// non-terminal runs of that action. <c>&lt;= 0</c> disables the quota (unbounded).
    /// </summary>
    public int MaxRunsPerUserPerAction { get; set; } = 5;

    /// <summary>
    /// Multiplier applied to <see cref="MaxRunsPerUserPerAction"/> for the OWNER running
    /// their OWN action (owners are not draining a foreign treasury). <c>&lt;= 0</c> ⇒ owner is exempt (unbounded).
    /// </summary>
    public int OwnerLimitMultiplier { get; set; } = 4;

    /// <summary>
    /// When true, <see cref="AZOA.WebAPI.Managers.ActionManager.PublishAsync"/> stages validated workflows
    /// in <c>PendingApproval</c> metadata state (leaving status <c>Draft</c>) until a node operator approves.
    /// </summary>
    public bool RequireOperatorApprovalForPublish { get; set; }

    /// <summary>Most workflows (any status) one member may own; <c>&lt;= 0</c> is unbounded. Key <c>ActionDefinition:MaxWorkflowsPerMember</c>.</summary>
    public int MaxWorkflowsPerMember { get; set; } = 50;

    /// <summary>Most publish attempts one member may make in a rolling 24 hours; <c>&lt;= 0</c> is unbounded. Key <c>ActionDefinition:MaxPublishesPerMemberPerDay</c>.</summary>
    public int MaxPublishesPerMemberPerDay { get; set; } = 20;

    /// <summary>Most private blueprints and (separately) step presets one non-developer member may create; <c>&lt;= 0</c> is unbounded. Key <c>ActionDefinition:MaxTemplatesPerMember</c>.</summary>
    public int MaxTemplatesPerMember { get; set; } = 20;

    /// <summary>Bind the options from configuration; falls back to defaults for any absent key.</summary>
    public static ActionRunQuotaOptions FromConfiguration(IConfiguration config)
    {
        var opts = new ActionRunQuotaOptions();
        var section = config.GetSection(SectionName);
        if (section.GetValue<int?>(nameof(MaxRunsPerUserPerAction)) is { } max)
            opts.MaxRunsPerUserPerAction = max;
        if (section.GetValue<int?>(nameof(OwnerLimitMultiplier)) is { } mult)
            opts.OwnerLimitMultiplier = mult;
        if (section.GetValue<int?>(nameof(MaxWorkflowsPerMember)) is { } maxWorkflows)
            opts.MaxWorkflowsPerMember = maxWorkflows;
        if (section.GetValue<int?>(nameof(MaxTemplatesPerMember)) is { } maxTemplates)
            opts.MaxTemplatesPerMember = maxTemplates;
        if (section.GetValue<int?>(nameof(MaxPublishesPerMemberPerDay)) is { } maxPublishes)
            opts.MaxPublishesPerMemberPerDay = maxPublishes;
        if (section.GetValue<bool?>(nameof(RequireOperatorApprovalForPublish)) is { } requireApproval)
            opts.RequireOperatorApprovalForPublish = requireApproval;
        return opts;
    }

    /// <summary>The effective non-terminal-run ceiling for a run-start, or null when unbounded.</summary>
    public int? EffectiveLimit(bool isOwner)
    {
        if (!isOwner)
            return MaxRunsPerUserPerAction > 0 ? MaxRunsPerUserPerAction : (int?)null;

        // Owner path.
        if (OwnerLimitMultiplier <= 0 || MaxRunsPerUserPerAction <= 0)
            return null; // exempt / base unbounded
        return MaxRunsPerUserPerAction * OwnerLimitMultiplier;
    }
}
