namespace AZOA.WebAPI.Models.DeveloperAccess;

/// <summary>Wire values of <c>developer_access_request.status</c>.</summary>
public static class DeveloperAccessStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Declined = "declined";

    public static bool IsKnown(string? status) => status is Pending or Approved or Declined;
}

/// <summary>Stable codes a refused developer-access call carries.</summary>
public static class DeveloperAccessCodes
{
    public const string AlreadyDeveloper = "DEVELOPER_ACCESS_ALREADY_GRANTED";
    public const string RequestOpen = "DEVELOPER_ACCESS_REQUEST_OPEN";
    public const string Cooldown = "DEVELOPER_ACCESS_COOLDOWN";
    public const string Required = "DEVELOPER_ACCESS_REQUIRED";
    public const string InvalidPurpose = "DEVELOPER_ACCESS_INVALID_PURPOSE";
    public const string InvalidReason = "DEVELOPER_ACCESS_INVALID_REASON";
    public const string NotPending = "DEVELOPER_ACCESS_NOT_PENDING";
    public const string Concurrent = "DEVELOPER_ACCESS_CONCURRENT_CHANGE";
}

/// <summary>Body of <c>POST /api/developer-access/requests</c>.</summary>
public sealed class DeveloperAccessRequestBody
{
    /// <summary>What the member is building; 1-500 characters.</summary>
    public string? Purpose { get; set; }
}

/// <summary>Body of an operator decision.</summary>
public sealed class DeveloperAccessDecisionBody
{
    public bool Approve { get; set; }

    /// <summary>Required (1-500 characters) when declining; shown to the member.</summary>
    public string? Reason { get; set; }
}

/// <summary>A member's request as they see it; <see cref="RetryAfter"/> is set only on a declined request still in its cooldown.</summary>
public sealed record DeveloperAccessRequestView(
    Guid UserId,
    string Purpose,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? DecidedAt,
    string? DecisionReason,
    DateTimeOffset? RetryAfter);

/// <summary>The member's developer-access state: whether they can create API keys now, and their latest request.</summary>
public sealed record DeveloperAccessStatusView(bool CanCreateKeys, DeveloperAccessRequestView? Request);

/// <summary>An operator-queue row: the request plus who decided it.</summary>
public sealed record DeveloperAccessQueueItem(
    Guid UserId,
    string Purpose,
    string Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset? DecidedAt,
    string? DecidedBy,
    string? DecisionReason);
