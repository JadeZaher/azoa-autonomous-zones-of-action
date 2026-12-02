using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.DeveloperAccess;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.OperatorAttestation;

namespace AZOA.WebAPI.Services.DeveloperAccess;

/// <summary>Member requests for developer access and the operator decision; see <c>Services/DeveloperAccess/AGENTS.md</c>.</summary>
public sealed class DeveloperAccessService(
    IDeveloperAccessStore store,
    IUserStore users,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<DeveloperAccessService> logger)
{
    public const string AutoApproveKey = "DeveloperAccess:AutoApprove";
    public const string DeclineCooldownHoursKey = "DeveloperAccess:DeclineCooldownHours";
    public const string AutoActor = "auto:test-posture";
    public const int MaxTextLength = 500;
    private const int DefaultCooldownHours = 24;

    /// <summary>Whether the member holds a role that may create and manage their own API keys right now (live store role).</summary>
    public async Task<bool> HasDeveloperRoleAsync(Guid userId, CancellationToken ct)
        => await users.GetByIdAsync(userId, ct) is { IsError: false, Result: { } user } && AzoaDappRoles.CanDevelop(user.DappRole);

    /// <summary>The member's developer-access state.</summary>
    public async Task<AZOAResult<DeveloperAccessStatusView>> GetStatusAsync(Guid userId, CancellationToken ct)
    {
        var loaded = await users.GetByIdAsync(userId, ct);
        if (loaded.IsError || loaded.Result is null)
            return AZOAResult<DeveloperAccessStatusView>.FailureWithCode("Member not found.", AzoaErrorCodes.NotFound);
        var row = await store.GetAsync(userId, ct);
        return AZOAResult<DeveloperAccessStatusView>.Success(new DeveloperAccessStatusView(
            AzoaDappRoles.CanDevelop(loaded.Result.DappRole), row is null ? null : ToView(row)));
    }

    /// <summary>Opens the member's one request; in a test posture with <c>DeveloperAccess:AutoApprove</c> on, it is approved at once.</summary>
    public async Task<AZOAResult<DeveloperAccessStatusView>> RequestAsync(Guid userId, string? purposeText, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var purpose = purposeText?.Trim();

        async Task<AZOAResult<DeveloperAccessStatusView>> Refuse(string code, string message)
        {
            await store.AppendAuditAsync(NewAudit("request", "refused", code, userId, userId.ToString("N"), message), ct);
            return AZOAResult<DeveloperAccessStatusView>.FailureWithCode(message, code);
        }

        if (string.IsNullOrEmpty(purpose) || purpose.Length > MaxTextLength || purpose.Any(char.IsControl))
            return AZOAResult<DeveloperAccessStatusView>.FailureWithCode(
                $"Tell us what you are building, in 1-{MaxTextLength} characters.", DeveloperAccessCodes.InvalidPurpose);
        if (userId == NodeOperatorIdentity.UserId)
            return AZOAResult<DeveloperAccessStatusView>.FailureWithCode("The node operator identity cannot request developer access.", AzoaErrorCodes.Forbidden);

        var loaded = await users.GetByIdAsync(userId, ct);
        if (loaded.IsError || loaded.Result is not { IsActive: true } member)
            return AZOAResult<DeveloperAccessStatusView>.FailureWithCode("Member not found.", AzoaErrorCodes.NotFound);
        if (AzoaDappRoles.CanDevelop(member.DappRole))
            return await Refuse(DeveloperAccessCodes.AlreadyDeveloper, "You already have developer access.");

        var existing = await store.GetAsync(userId, ct);
        if (existing is { Status: DeveloperAccessStatuses.Pending })
            return await Refuse(DeveloperAccessCodes.RequestOpen, "You already have a request waiting for review.");
        if (existing is { Status: DeveloperAccessStatuses.Declined } && RetryAfter(existing) is { } retryAfter && retryAfter > now)
            return await Refuse(DeveloperAccessCodes.Cooldown, $"Your last request was declined. You can ask again after {retryAfter:O}.");

        var candidate = new DeveloperAccessRequest
        {
            Id = userId.ToString("N"),
            Purpose = purpose,
            Status = DeveloperAccessStatuses.Pending,
            RequestedAt = now,
            Version = (existing?.Version ?? -1) + 1,
        };
        var audit = NewAudit("request", "ok", null, userId, userId.ToString("N"), purpose);
        if (!await store.TryOpenAsync(candidate, existing?.Version, audit, ct))
            return await Refuse(DeveloperAccessCodes.RequestOpen, "You already have a request waiting for review.");

        if (AutoApproves())
        {
            var decided = await DecideCoreAsync(candidate, approve: true, AutoActor, reason: null, ct);
            if (decided.IsError)
                logger.LogWarning("Developer access auto-approval did not complete for {UserId}: {Code}.", userId, decided.Code);
        }
        return await GetStatusAsync(userId, ct);
    }

    /// <summary>Operator queue, newest first.</summary>
    public async Task<AZOAResult<IReadOnlyList<DeveloperAccessQueueItem>>> ListAsync(string? status, int limit, CancellationToken ct)
    {
        if (status is not null && !DeveloperAccessStatuses.IsKnown(status))
            return AZOAResult<IReadOnlyList<DeveloperAccessQueueItem>>.FailureWithCode("status must be pending, approved or declined.", AzoaErrorCodes.InvalidRequest);
        var rows = await store.ListAsync(status, limit, ct);
        return AZOAResult<IReadOnlyList<DeveloperAccessQueueItem>>.Success(rows.Select(ToQueueItem).ToArray());
    }

    /// <summary>Operator decision; approval grants only the developer role (see <see cref="GrantDeveloperRoleAsync"/>).</summary>
    public async Task<AZOAResult<DeveloperAccessQueueItem>> DecideAsync(Guid userId, DeveloperAccessDecisionBody body, OperatorActor actor, CancellationToken ct)
    {
        var reason = body.Reason?.Trim();
        if (reason is { Length: > MaxTextLength } || reason?.Any(char.IsControl) == true || (!body.Approve && string.IsNullOrEmpty(reason)))
            return AZOAResult<DeveloperAccessQueueItem>.FailureWithCode(
                $"A reason of 1-{MaxTextLength} characters is required to decline.", DeveloperAccessCodes.InvalidReason);

        var row = await store.GetAsync(userId, ct);
        if (row is null)
            return AZOAResult<DeveloperAccessQueueItem>.FailureWithCode("No request exists for this member.", AzoaErrorCodes.NotFound);
        // Re-approving an approved row only re-applies the (idempotent) role grant, which heals a grant that failed after the decision committed.
        if (row.Status == DeveloperAccessStatuses.Approved && body.Approve)
        {
            var healed = await GrantDeveloperRoleAsync(userId, ct);
            return healed ? AZOAResult<DeveloperAccessQueueItem>.Success(ToQueueItem(row), "Already approved; role confirmed.")
                : AZOAResult<DeveloperAccessQueueItem>.FailureWithCode("The role could not be granted; retry.", AzoaErrorCodes.DependencyUnavailable);
        }
        if (row.Status != DeveloperAccessStatuses.Pending)
            return AZOAResult<DeveloperAccessQueueItem>.FailureWithCode($"The request is {row.Status}, not pending.", DeveloperAccessCodes.NotPending);

        var decided = await DecideCoreAsync(row, body.Approve, actor.AuditActor, reason, ct);
        return decided.IsError
            ? AZOAResult<DeveloperAccessQueueItem>.FailureWithCode(decided.Message, decided.Code ?? AzoaErrorCodes.Conflict)
            : AZOAResult<DeveloperAccessQueueItem>.Success(ToQueueItem((await store.GetAsync(userId, ct))!), decided.Message);
    }

    private async Task<AZOAResult<bool>> DecideCoreAsync(DeveloperAccessRequest row, bool approve, string actor, string? reason, CancellationToken ct)
    {
        var userId = Guid.ParseExact(row.Id, "N");
        var audit = NewAudit(approve ? "approve" : "decline", "ok", null, userId, actor, reason);
        if (!await store.TryDecideAsync(row, approve ? DeveloperAccessStatuses.Approved : DeveloperAccessStatuses.Declined, actor, reason, clock.GetUtcNow(), audit, ct))
            return AZOAResult<bool>.FailureWithCode("The request changed concurrently; read it and retry.", DeveloperAccessCodes.Concurrent);
        if (approve && !await GrantDeveloperRoleAsync(userId, ct))
            return AZOAResult<bool>.FailureWithCode("Approved, but the role could not be granted; approve again to retry.", AzoaErrorCodes.DependencyUnavailable);
        logger.LogInformation("Developer access {Decision} for {UserId} by {Actor}.", approve ? "approved" : "declined", userId, actor);
        return AZOAResult<bool>.Success(true, approve ? "Approved." : "Declined.");
    }

    /// <summary>Raises a plain member to <c>dapp:developer</c> and nothing else; never downgrades a developer or manager, and never touches the operator identity.</summary>
    private async Task<bool> GrantDeveloperRoleAsync(Guid userId, CancellationToken ct)
    {
        if (userId == NodeOperatorIdentity.UserId)
            return false;
        var loaded = await users.GetByIdAsync(userId, ct);
        if (loaded.IsError || loaded.Result is not { IsActive: true })
            return false;
        if (AzoaDappRoles.CanDevelop(loaded.Result.DappRole))
            return true;
        return !(await users.TryAssignDappRoleAsync(userId, loaded.Result.DappRole, AzoaDappRoles.Developer, ct)).IsError;
    }

    private bool AutoApproves()
        => bool.TryParse(configuration[AutoApproveKey], out var enabled) && enabled
            && OperatorAttestationPosture.Evaluate(configuration).Allowed;

    private DateTimeOffset? RetryAfter(DeveloperAccessRequest row)
    {
        if (row.Status != DeveloperAccessStatuses.Declined || row.DecidedAt is not { } decidedAt)
            return null;
        var hours = Math.Clamp(configuration.GetValue<int?>(DeclineCooldownHoursKey) ?? DefaultCooldownHours, 0, 24 * 30);
        return decidedAt.AddHours(hours);
    }

    private DeveloperAccessRequestView ToView(DeveloperAccessRequest row)
        => new(Guid.ParseExact(row.Id, "N"), row.Purpose, row.Status, row.RequestedAt, row.DecidedAt, row.DecisionReason,
            RetryAfter(row) is { } after && after > clock.GetUtcNow() ? after : null);

    private static DeveloperAccessQueueItem ToQueueItem(DeveloperAccessRequest row)
        => new(Guid.ParseExact(row.Id, "N"), row.Purpose, row.Status, row.RequestedAt, row.DecidedAt, row.DecidedBy, row.DecisionReason);

    private static DeveloperAccessAudit NewAudit(string action, string outcome, string? code, Guid userId, string actor, string? detail)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Action = action,
            Outcome = outcome,
            RefusalCode = code,
            UserId = userId.ToString("N"),
            Actor = actor,
            Detail = detail,
        };
}
