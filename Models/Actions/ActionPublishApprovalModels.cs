namespace AZOA.WebAPI.Models.Actions;

/// <summary>Metadata keys stored on <see cref="ActionDefinition.Metadata"/> for operator publish approval.</summary>
public static class PublishApprovalMetadataKeys
{
    public const string Status = "publishApprovalStatus";
    public const string VersionHash = "publishApprovalVersionHash";
    public const string RequestedAt = "publishApprovalRequestedAt";
    public const string RequestedBy = "publishApprovalRequestedBy";
    public const string DecidedAt = "publishApprovalDecidedAt";
    public const string DecidedBy = "publishApprovalDecidedBy";
    public const string Reason = "publishApprovalReason";

}

/// <summary>Typed refusal codes of a run start and of member template creation.</summary>
public static class ActionRunCodes
{
    /// <summary>The published graph differs from the revision the runner reviewed.</summary>
    public const string WorkflowChanged = "WORKFLOW_CHANGED";

    /// <summary>A non-owner start carried no reviewed hash.</summary>
    public const string ReviewRequired = "WORKFLOW_REVIEW_REQUIRED";

    /// <summary>A non-developer's shared workflow contains a step that changes or deletes an existing object.</summary>
    public const string SharedChangesExisting = "SHARED_WORKFLOW_CHANGES_EXISTING";

    /// <summary>A member (non-developer) asked for a public blueprint or step preset.</summary>
    public const string TemplatePublicNeedsDeveloper = "TEMPLATE_PUBLIC_REQUIRES_DEVELOPER";

    /// <summary>A stop landed, but some steps had already been admitted or finished (the result message names them).</summary>
    public const string StoppedAfterStepsRan = "RUN_STOPPED_AFTER_STEPS_RAN";

    /// <summary>A stop found the run already finished.</summary>
    public const string RunAlreadyEnded = "RUN_ALREADY_ENDED";

    /// <summary>The run kept changing while a stop tried to land; reload and retry.</summary>
    public const string RunChanged = "RUN_CHANGED";
}

/// <summary>Counter kinds in <c>member_authoring_counter</c>.</summary>
public static class MemberCounterKinds
{
    public const string Workflow = "workflow";
    public const string Publish = "publish";
    public const string Blueprint = "blueprint";
    public const string StepPreset = "preset";
}

/// <summary>Metadata a member-published workflow carries so the shared list can label it apart from system templates.</summary>
public static class CommunityMetadataKeys
{
    public const string Label = "community.label";
    public const string LabelValue = "Community";

    /// <summary>The author's display name as of the publish.</summary>
    public const string Author = "community.author";

    public const string AnonymousAuthor = "Community member";

    private static readonly string[] ReservedNames = ["azoa", "official", "team", "admin", "support", "system", "operator"];

    /// <summary>
    /// The name shown next to a community workflow. A username with any character outside ASCII letters, digits, space, hyphen and
    /// underscore after NFKC normalization, or that contains a reserved word once case and separators are ignored (so "A-Z_O-A" and "Official Team" both match), is not shown: it could pass for the node itself.
    /// </summary>
    public static string DisplayName(string? username)
    {
        // NFKC folds full-width and compatibility forms to ASCII; whatever is still outside ASCII letters, digits, space, hyphen and
        // underscore (a Cyrillic look-alike, a dot, an at sign) is not shown at all.
        var name = username?.Normalize(System.Text.NormalizationForm.FormKC).Trim();
        if (string.IsNullOrEmpty(name) || name.Any(c => !(c < 128 && (char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_'))))
            return AnonymousAuthor;
        var squashed = new string(name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        return ReservedNames.Any(squashed.Contains) ? AnonymousAuthor : name;
    }
}

/// <summary>Lifecycle values recorded under <see cref="PublishApprovalMetadataKeys.Status"/>.</summary>
public static class ActionPublishApprovalStatuses
{
    public const string PendingApproval = "PendingApproval";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";

    /// <summary>An operator removed a published workflow; the author cannot republish that workflow.</summary>
    public const string TakenDown = "TakenDown";
}

/// <summary>Current node operator workflow publish approval policy state.</summary>
public sealed record ActionPublishApprovalPolicyView(
    bool RequireOperatorApprovalForPublish,
    DateTimeOffset UpdatedAt,
    string? UpdatedBy);

/// <summary>Operator update payload for workflow publish approval policy.</summary>
public sealed class ActionPublishApprovalPolicyUpdateRequest
{
    public bool RequireOperatorApprovalForPublish { get; set; }
}

/// <summary>Operator approve/reject decision payload for a pending workflow publish request.</summary>
public sealed class ActionPublishApprovalDecisionRequest
{
    public bool Approve { get; set; }
    public string? Reason { get; set; }
}

/// <summary>Operator takedown payload for a published workflow.</summary>
public sealed class ActionTakedownRequest
{
    /// <summary>Why the workflow is removed; required, recorded on the workflow.</summary>
    public string? Reason { get; set; }
}

/// <summary>Summary view of a workflow action participating in operator publish approval review.</summary>
public sealed record ActionPublishApprovalSummary(
    Guid ActionId,
    string Name,
    string? Description,
    Guid UserId,
    bool IsPublic,
    string Status,
    string ApprovalStatus,
    string? VersionHash,
    int NodeCount,
    int EdgeCount,
    string? RequestedAt,
    string? RequestedBy,
    string? DecidedAt,
    string? DecidedBy,
    string? Reason);
