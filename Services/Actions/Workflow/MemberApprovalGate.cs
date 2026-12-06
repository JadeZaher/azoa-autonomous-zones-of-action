using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Services.Actions.Approvals;
using AZOA.WebAPI.Services.StepUp;
using Microsoft.Extensions.Options;
using Row = AZOA.WebAPI.Persistence.SurrealDb.Models.MemberApproval;

namespace AZOA.WebAPI.Services.Actions.Workflow;

/// <summary>Bound from <c>MemberApproval</c>; see Services/Actions/Approvals/AGENTS.md §options.</summary>
public sealed class MemberApprovalOptions
{
    public const string SectionName = "MemberApproval";

    /// <summary>Maximum spec lifetime of a parked approval.</summary>
    public static readonly TimeSpan MaxExpiry = TimeSpan.FromDays(7);

    /// <summary>How long a parked member step waits before the run fails (default 2 days, at most 7).</summary>
    public TimeSpan Expiry { get; set; } = TimeSpan.FromDays(2);

    /// <summary>Maximum age of <c>auth_time</c> for a session-tier approval.</summary>
    public TimeSpan RecentLoginWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Lifetime of a D3 step pre-authorisation.</summary>
    public TimeSpan PreauthorisationLifetime { get; set; } = TimeSpan.FromDays(30);

    public TimeSpan ClampedExpiry => Expiry <= TimeSpan.Zero || Expiry > MaxExpiry ? MaxExpiry : Expiry;
}

/// <summary>A step waiting for the member: node-authored title and facts first; the author's label is secondary.</summary>
public sealed record MemberStepView(Guid ExecutionId, Guid NodeId, string StepKind, string Title, IReadOnlyList<StepFact> Facts,
    bool Approvable, string Digest, string AuthorStepName, long ExpectedVersion, string IntentHash,
    string ApprovalId, string Tier, DateTimeOffset ExpiresAt, string? DeviceApprovalId, string? DeviceApprovalStatus, bool CanPreAuthorise);

/// <summary>The member's page for one run.</summary>
public sealed record MemberRunView(Guid RunId, string Status, DateTime StartedAt, AskedBy? StartedBy, string AuthorWorkflowName,
    IReadOnlyList<MemberStepView> WaitingForYou);

/// <summary>One line of the member's "Action required" list.</summary>
public sealed record PendingApprovalSummary(string ApprovalId, Guid RunId, Guid ExecutionId, string WorkflowName, string StepKind, string Title,
    string Tier, DateTimeOffset ExpiresAt, AskedBy? AskedBy);

/// <summary>What the member's approval sends: the digest shown, optionally the device approval and a D3 pre-authorisation.</summary>
public sealed record MemberApprovalBody(string? Digest, string? DeviceApprovalId = null, bool AlsoAllowThisKind = false);

/// <summary>What stopping a run came to.</summary>
public enum MemberStopOutcome { NotFound, Stopped, NotStoppable }

/// <summary>Stop result shown to the member; <c>StepsAlreadyRan</c> means the page must not say nothing changed.</summary>
public sealed record MemberStopResult(MemberStopOutcome Outcome, string Message, bool StepsAlreadyRan);

/// <summary>A D3 standing yes: this step kind of this workflow version, for this connection.</summary>
public sealed record PreauthorisationView(string Id, string GrantId, string ClientHost, string WorkflowName, string VersionHash, string StepKind, DateTimeOffset ExpiresAt);

/// <summary>Result of asking for a device approval; <see cref="State"/> is <c>requested</c> or <c>device_required</c>.</summary>
public sealed record DeviceApprovalRequested(string State, string? DeviceApprovalId, DateTimeOffset? ExpiresAt, string Message);

/// <summary>
/// The member-approval primitive (spec §E rule 2, D2, D3): parks a member step of a delegated run bound to its frozen input hash,
/// serves the node-authored view, and completes it once with the tier its kind needs. See Services/Actions/Approvals/AGENTS.md §gate.
/// </summary>
public sealed class MemberApprovalGate(
    IActionRunStore runs, IActionNodeExecutionStore executions, IActionManager actions, MemberStepRenderer renderer,
    ActionSigningAuthorizationService authorization, Providers.Stores.Surreal.SurrealActionSigningAuthorizationStore authorizations,
    IMemberApprovalStore store, WorkflowStartConfirmations confirmations, IStepUpApprovalService stepUp, IStepUpApprovalStore stepUpApprovals,
    IUserStore users, McpConnector.IMcpGrantStore connections, IConfiguration configuration, IOptions<MemberApprovalOptions> options, TimeProvider clock,
    IStepUpDeviceStore devices, IOptions<StepUpOptions> stepUpOptions, ILogger<MemberApprovalGate> logger,
    SurrealForge.Client.Query.ISurrealExecutor executor)
{
    /// <summary>The member's live D3 pre-authorisations on live connections.</summary>
    public async Task<IReadOnlyList<PreauthorisationView>> ListPreauthorisationsAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var list = new List<PreauthorisationView>();
        foreach (var grant in await connections.ListLiveGrantsAsync(userId.ToString("N"), now, ct))
            list.AddRange((await store.ListPreauthorisationsAsync(grant.Id, ct))
                .Where(row => row.UserId == userId.ToString("N") && row.RevokedAt is null && row.ExpiresAt > now)
                .Select(row => new PreauthorisationView(row.Id, grant.Id, grant.ClientHost, AZOA.WebAPI.Helpers.DisplayText.Clean(row.ActionName), row.PublishedVersionHash, row.StepKind, row.ExpiresAt)));
        return list;
    }

    /// <summary>Withdraws one of the member's pre-authorisations.</summary>
    public async Task<bool> RevokePreauthorisationAsync(Guid userId, string id, CancellationToken ct)
        => await store.GetPreauthorisationAsync(id, ct) is { } row && row.UserId == userId.ToString("N")
           && await store.RevokePreauthorisationAsync(id, clock.GetUtcNow(), ct);

    public const string DeviceActionKind = "azoa.workflow.step";
    public const string DeviceResourceType = "workflow_step";
    public const string DeviceRequired = "DEVICE_REQUIRED";
    public const string DeviceNotYetUsable = "DEVICE_NOT_YET_USABLE";
    public const string EnrolMessage = "Enrol the AZOA Authenticator to approve this. This step changes custody or moves value, so it needs your device.";

    public static string ApprovalId(Guid runId, Guid nodeId, string frozenInputHash)
        => Hex32(runId.ToString("N") + "|" + nodeId.ToString("N") + "|" + frozenInputHash);

    public static string PreauthorisationId(Guid userId, string grantId, Guid actionId, string versionHash, ActionNodeType kind)
        => Hex32(string.Join('|', userId.ToString("N"), grantId, actionId.ToString("N"), versionHash, kind.ToString()));

    /// <summary>Writes the request row when a member step parks (idempotent per frozen input).</summary>
    public async Task ParkAsync(ActionRun run, ActionNode node, ActionNodeExecution execution, string frozenInputHash, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var created = await store.TryCreateApprovalAsync(new Row
        {
            Id = ApprovalId(run.Id, node.Id, frozenInputHash),
            UserId = run.UserId.ToString("N"), RunId = run.Id.ToString("N"), NodeId = node.Id.ToString("N"), ExecutionId = execution.Id.ToString("N"),
            StepKind = node.NodeType.ToString(), ActionId = run.ActionId.ToString("N"), PublishedVersionHash = run.PublishedVersionHash ?? string.Empty,
            FrozenInputHash = frozenInputHash, GrantId = ActionStepPolicy.DelegatedGrantOf(run) ?? "none",
            Tier = ActionStepPolicy.TierOf(node.NodeType) == MemberApprovalTier.Device ? "device" : "session",
            CreatedAt = now, ExpiresAt = now + options.Value.ClampedExpiry,
        }, ct);
        if (!created && await store.GetApprovalAsync(ApprovalId(run.Id, node.Id, frozenInputHash), ct) is { } existing)
        {
            // Re-asking never extends past the original request's ceiling (F7).
            var ceiling = existing.CreatedAt + MemberApprovalOptions.MaxExpiry;
            var expires = now + options.Value.ClampedExpiry;
            await store.ReopenApprovalAsync(existing.Id, expires < ceiling ? expires : ceiling, ct);
        }
    }

    /// <summary>
    /// D3 at admission: true (and an audit row written) when the member pre-authorised this kind for this workflow version on this
    /// connection. The never-list is re-checked here, whatever the stored row says.
    /// </summary>
    public async Task<bool> IsPreauthorisedAsync(ActionRun run, ActionNode node, ActionNodeExecution execution, string frozenInputHash, CancellationToken ct)
    {
        if (!ActionStepPolicy.CanPreAuthorise(node.NodeType) || ActionStepPolicy.DelegatedGrantOf(run) is not { } grantId
            || string.IsNullOrEmpty(run.PublishedVersionHash)) return false;
        var id = PreauthorisationId(run.UserId, grantId, run.ActionId, run.PublishedVersionHash, node.NodeType);
        if (await store.GetPreauthorisationAsync(id, ct) is not { RevokedAt: null } row || row.ExpiresAt <= clock.GetUtcNow()) return false;
        // A pre-authorisation dies with its connection.
        if (await connections.GetGrantAsync(grantId, ct) is not { RevokedAt: null }) return false;
        await ParkAsync(run, node, execution, frozenInputHash, ct);
        await store.TryDecideApprovalAsync(ApprovalId(run.Id, node.Id, frozenInputHash), "preauthorised", "preauthorisation:" + id, null, clock.GetUtcNow(), ct);
        return true;
    }

    /// <summary>True when the member's recorded approval (digest first in its reason) still matches a fresh render.</summary>
    public async Task<bool> StillHoldsAsync(ActionRun run, ActionNode node, ActionNodeExecution candidate, CancellationToken ct)
    {
        if (candidate.FrozenInput is null) return false;
        var witness = JsonSerializer.Deserialize<WorkflowSigningWitness>(candidate.SigningAuthorityJson!);
        if (witness?.AuthorizationId is not { } authorizationId
            || await authorizations.GetAsync(authorizationId.ToString("N"), ct) is not { Reason: { } reason }
            || !reason.StartsWith("digest:", StringComparison.Ordinal) || reason.Length < 71) return false;
        var rendered = await renderer.RenderAsync(run.UserId, node.NodeType, candidate.FrozenInput);
        return rendered.Approvable && string.Equals(reason[7..71],
            MemberStepRenderer.Digest(run.Id, node.Id, node.NodeType, CanonicalJson.HashCanonical(candidate.FrozenInput), rendered), StringComparison.Ordinal);
    }

    /// <summary>The member's run page; expired or device-rejected steps fail the run here and are not listed.</summary>
    public async Task<MemberRunView?> GetRunAsync(Guid userId, Guid runId, CancellationToken ct)
    {
        if (await actions.GetRunAsync(runId, userId) is not { IsError: false, Result: { } run } || run.UserId != userId) return null;
        var action = run.DefinitionSnapshotJson is not null ? ActionRunSnapshot.Read(run) : (await actions.GetAsync(run.ActionId, userId)).Result;
        var steps = (await executions.GetByRunIdAsync(runId, ct)).Result ?? [];
        var waiting = new List<MemberStepView>();
        foreach (var step in steps.Where(step => step.RecoveryState == ActionStepPolicy.NeedsMemberAction
                     && step.FrozenInput is not null && step.SigningAuthorityJson is null && step.State is ActionNodeState.Pending or ActionNodeState.Running))
        {
            var node = action?.Nodes.FirstOrDefault(candidate => candidate.Id == step.NodeId);
            if (node is null) continue;
            var intentHash = CanonicalJson.HashCanonical(step.FrozenInput!);
            var approvalId = ApprovalId(run.Id, node.Id, intentHash);
            var row = await store.GetApprovalAsync(approvalId, ct);
            if (row is null)
            {
                await ParkAsync(run, node, step, intentHash, ct);
                row = await store.GetApprovalAsync(approvalId, ct);
            }
            if (row is null || await SettleAsync(run, row, ct) is not "pending") continue;
            var rendered = await renderer.RenderAsync(userId, node.NodeType, step.FrozenInput!);
            var device = row.DeviceApprovalId is { } deviceId ? await stepUpApprovals.GetAsync(deviceId, ct) : null;
            waiting.Add(new MemberStepView(step.Id, step.NodeId, node.NodeType.ToString(), rendered.Title, rendered.Facts, rendered.Approvable,
                MemberStepRenderer.Digest(run.Id, step.NodeId, node.NodeType, intentHash, rendered), AZOA.WebAPI.Helpers.DisplayText.Clean(node.Name), step.Version, intentHash,
                row.Id, row.Tier, row.ExpiresAt, row.DeviceApprovalId, device?.Status, ActionStepPolicy.CanPreAuthorise(node.NodeType)));
        }
        return new MemberRunView(run.Id, run.Status.ToString(), run.StartedAt, await confirmations.AskedByAsync(ActionStepPolicy.DelegatedGrantOf(run), ct),
            AZOA.WebAPI.Helpers.DisplayText.Clean(action?.Name), waiting);
    }

    /// <summary>Every step waiting for the member, across runs.</summary>
    public async Task<IReadOnlyList<PendingApprovalSummary>> ListPendingAsync(Guid userId, CancellationToken ct)
    {
        var list = new List<PendingApprovalSummary>();
        foreach (var runId in (await store.ListPendingApprovalsAsync(userId.ToString("N"), ct)).Select(row => Guid.ParseExact(row.RunId, "N")).Distinct())
            if (await GetRunAsync(userId, runId, ct) is { } view)
                list.AddRange(view.WaitingForYou.Select(step => new PendingApprovalSummary(step.ApprovalId, view.RunId, step.ExecutionId,
                    view.AuthorWorkflowName, step.StepKind, step.Title, step.Tier, step.ExpiresAt, view.StartedBy)));
        return list;
    }

    /// <summary>Sends the node-authored request to the member's enrolled authenticator (device tier only).</summary>
    public async Task<AZOAResult<DeviceApprovalRequested>> RequestDeviceApprovalAsync(Guid userId, Guid runId, Guid executionId, string? digest, CancellationToken ct)
    {
        if (await WaitingAsync(userId, runId, executionId, digest, ct) is not { } found) return Refuse<DeviceApprovalRequested>(_lastRefusal);
        var (run, step) = found;
        if (step.Tier != "device") return Refuse<DeviceApprovalRequested>("This step is approved with your session; no device is needed.");
        var device = await stepUp.FindActiveDeviceAsync(userId.ToString("N"), ct);
        if (device is null) return AZOAResult<DeviceApprovalRequested>.Success(new(DeviceRequired, null, null, EnrolMessage));
        if (await DeviceNotYetUsableAsync(userId, device.Id, ct) is { } wait) return AZOAResult<DeviceApprovalRequested>.Success(new(DeviceNotYetUsable, null, null, wait));
        if (string.IsNullOrEmpty(configuration["Oidc:Issuer"])) return Refuse<DeviceApprovalRequested>("Device approvals are not configured on this node.");
        var tenant = Tenant(run);
        var created = await stepUp.CreateAsync(Spec(userId, device.Id, tenant, run, step, step.Digest), ct);
        if (created.Status is not ("pending" or "approved"))
            created = await stepUp.CreateAsync(Spec(userId, device.Id, tenant, run, step, step.Digest + ":" + Guid.NewGuid().ToString("N")), ct);
        await store.SetDeviceApprovalAsync(step.ApprovalId, created.Id, ct);
        return AZOAResult<DeviceApprovalRequested>.Success(new("requested", created.Id, created.ExpiresAt, "Approve it in the AZOA Authenticator, then come back here."));
    }

    /// <summary>
    /// The one completion path: digest equal to a fresh render, describable, the member's own first-party login, and the tier's proof —
    /// a recent login (session) or a matching approved device request consumed once (device). Optional D3 pre-authorisation.
    /// </summary>
    public async Task<AZOAResult<ActionSigningAuthorizationReceipt>> ApproveAsync(Guid userId, Guid runId, Guid executionId, MemberApprovalBody body,
        ClaimsPrincipal member, CancellationToken ct)
    {
        if (await WaitingAsync(userId, runId, executionId, body.Digest, ct) is not { } found) return Refuse<ActionSigningAuthorizationReceipt>(_lastRefusal);
        var (run, step) = found;
        var kind = Enum.Parse<ActionNodeType>(step.StepKind);
        if (body.AlsoAllowThisKind && !ActionStepPolicy.CanPreAuthorise(kind))
            return Refuse<ActionSigningAuthorizationReceipt>("This kind of step can never be pre-authorised for an assistant.");
        if (body.AlsoAllowThisKind && ActionStepPolicy.DelegatedGrantOf(run) is null)
            return Refuse<ActionSigningAuthorizationReceipt>("Only steps an assistant asked for can be pre-authorised.");
        // Both tiers need a recent login on the approving session (F6a); the device tier adds the authenticator on top.
        if (!await AZOA.WebAPI.Helpers.FreshLoginEvidence.IsFreshAsync(member, userId, users, clock, options.Value.RecentLoginWindow, ct))
            return Refuse<ActionSigningAuthorizationReceipt>("Sign in again to approve this step.", StepUpErrorCodes.FreshLoginRequired);
        var decidedBy = "session";
        Models.StepUp.StepUpApproval? deviceApproval = null;
        if (step.Tier == "device")
        {
            var deviceApprovalId = body.DeviceApprovalId ?? step.DeviceApprovalId;
            if (deviceApprovalId is null) return Refuse<ActionSigningAuthorizationReceipt>("Approve this step in the AZOA Authenticator first.", DeviceRequired);
            if (await MatchingDeviceApprovalAsync(userId, run, step, deviceApprovalId, ct) is not { } matched)
                return Refuse<ActionSigningAuthorizationReceipt>("The device approval does not match this step, expired or was already used.", "DEVICE_APPROVAL_REFUSED");
            if (await DeviceNotYetUsableAsync(userId, matched.DeviceId, ct) is { } wait)
                return Refuse<ActionSigningAuthorizationReceipt>(wait, DeviceNotYetUsable);
            deviceApproval = matched;
            decidedBy = "device:" + matched.DeviceId;
        }
        // Authorise first: its execution-version CAS is the single-use guard, so a failure never burns the device approval (F7).
        var receipt = await authorization.AuthorizeAsync(executionId, new ActionSigningAuthorizationRequest(Guid.NewGuid(), step.ExpectedVersion, step.IntentHash,
            $"digest:{step.Digest} Member approved {step.StepKind} on the node: {AZOA.WebAPI.Helpers.DisplayText.Clean(step.Title, 300)}"), member, ct, memberApproval: true);
        if (receipt.IsError) return receipt;
        var now = clock.GetUtcNow();
        if (deviceApproval is not null && await stepUpApprovals.TryTransitionAsync(deviceApproval, "consumed", null, now, ct) is null)
            logger.LogWarning("Device approval {DeviceApprovalId} authorised step {ApprovalId} but was already consumed or changed.", deviceApproval.Id, step.ApprovalId);
        if (!await store.TryDecideApprovalAsync(step.ApprovalId, "approved", decidedBy, step.Digest, now, ct))
            logger.LogWarning("Member approval {ApprovalId} was authorised but its row had already been decided.", step.ApprovalId);
        if (body.AlsoAllowThisKind && ActionStepPolicy.DelegatedGrantOf(run) is { } grantId && !string.IsNullOrEmpty(run.PublishedVersionHash))
            await store.UpsertPreauthorisationAsync(new Persistence.SurrealDb.Models.MemberStepPreauthorisation
            {
                Id = PreauthorisationId(userId, grantId, run.ActionId, run.PublishedVersionHash, kind),
                UserId = userId.ToString("N"), GrantId = grantId, ActionId = run.ActionId.ToString("N"),
                ActionName = (await actions.GetRunAsync(runId, userId)).Result is { DefinitionSnapshotJson: not null } snapshot ? AZOA.WebAPI.Helpers.DisplayText.Clean(ActionRunSnapshot.Read(snapshot).Name) : "workflow",
                PublishedVersionHash = run.PublishedVersionHash, StepKind = kind.ToString(), CreatedAt = now, ExpiresAt = now + options.Value.PreauthorisationLifetime,
            }, ct);
        return receipt;
    }

    /// <summary>
    /// The member stops the run from the approval page (ActionManager.StopRunAsync: unfinished steps cancelled, never executed).
    /// Another member's run is not found; an ended run is not stoppable; pending approvals are recorded as rejected; a connector
    /// run gets a <c>member_stop_run</c> audit row. <see cref="MemberStopResult.StepsAlreadyRan"/> is true when a step was admitted
    /// concurrently and executed anyway (the message names it).
    /// </summary>
    public async Task<MemberStopResult> StopRunAsync(Guid userId, Guid runId, CancellationToken ct)
    {
        if (await actions.GetRunAsync(runId, userId) is not { IsError: false, Result: { } run } || run.UserId != userId)
            return new(MemberStopOutcome.NotFound, "This run was not found.", false);
        var view = await GetRunAsync(userId, runId, ct);
        var stopped = await actions.StopRunAsync(runId, "Stopped by the member from the approval page.", userId);
        if (stopped.IsError) return new(MemberStopOutcome.NotStoppable, stopped.Message ?? "This run has already finished.", false);
        foreach (var step in view?.WaitingForYou ?? [])
            await store.TryDecideApprovalAsync(step.ApprovalId, "rejected", "session", step.Digest, clock.GetUtcNow(), ct);
        if (ActionStepPolicy.DelegatedGrantOf(run) is { } grantId && await connections.GetGrantAsync(grantId, ct) is { } grant)
            await connections.AppendAuditAsync(new Models.Oidc.McpToolAudit
            {
                Id = Guid.NewGuid().ToString("N"), UserId = userId.ToString("N"), ClientId = grant.ClientId, GrantId = grantId,
                Tool = "member_stop_run", Target = runId.ToString("N"), Outcome = "ok", ConfirmedBy = "member",
            }, ct);
        var ran = stopped.Code == Models.Actions.ActionRunCodes.StoppedAfterStepsRan;
        return new(MemberStopOutcome.Stopped, ran ? stopped.Message ?? "Stopped, but some steps had already run." : "Stopped. No step ran.", ran);
    }

    // Lazily applies expiry and a device rejection; returns the row's resulting status.
    private async Task<string> SettleAsync(ActionRun run, Row row, CancellationToken ct)
    {
        if (row.Status != "pending") return row.Status;
        var now = clock.GetUtcNow();
        if (now >= row.ExpiresAt)
        {
            if (await store.TryDecideApprovalAsync(row.Id, "expired", "node", null, now, ct))
                await actions.StopRunAsync(run.Id, $"MEMBER_APPROVAL_EXPIRED: the {row.StepKind} step was not approved in time.", run.UserId);
            return "expired";
        }
        if (row.DeviceApprovalId is { } deviceId && await stepUpApprovals.GetAsync(deviceId, ct) is { Status: "rejected" })
        {
            if (await store.TryDecideApprovalAsync(row.Id, "rejected", "device:" + deviceId, null, now, ct))
                await actions.StopRunAsync(run.Id, $"The member rejected the {row.StepKind} step on their authenticator.", run.UserId);
            return "rejected";
        }
        return "pending";
    }

    private string _lastRefusal = "This step is not waiting for you.";

    private async Task<(ActionRun Run, MemberStepView Step)?> WaitingAsync(Guid userId, Guid runId, Guid executionId, string? digest, CancellationToken ct)
    {
        _lastRefusal = "This step is not waiting for you.";
        if (await GetRunAsync(userId, runId, ct) is not { } view || view.WaitingForYou.FirstOrDefault(step => step.ExecutionId == executionId) is not { } step
            || await runs.GetByIdAsync(runId, ct) is not { IsError: false, Result: { } run }) return null;
        if (!step.Approvable) { _lastRefusal = "This step cannot be described, so it cannot be approved here."; return null; }
        if (string.IsNullOrEmpty(digest) || !string.Equals(digest, step.Digest, StringComparison.Ordinal))
        { _lastRefusal = "The step changed since this page was shown. Reload it and check again."; return null; }
        return (run, step);
    }

    // Every field the device signed must equal what the node would ask for NOW (consumed after the authorisation lands).
    private async Task<Models.StepUp.StepUpApproval?> MatchingDeviceApprovalAsync(Guid userId, ActionRun run, MemberStepView step, string deviceApprovalId, CancellationToken ct)
    {
        var tenant = Tenant(run);
        var row = await stepUpApprovals.GetAsync(deviceApprovalId, ct);
        var requirement = new StepUpRequirement(userId, tenant, DeviceActionKind, DeviceResourceType, step.ApprovalId, null, null, Summary(step), Detail(run, step), string.Empty);
        if (row is null || row.RequesterKind != "azoa" || row.UserId != userId.ToString("N") || row.TenantId != tenant
            || row.ActionKind != DeviceActionKind || row.ResourceType != DeviceResourceType || row.ResourceId != step.ApprovalId
            || !StepUpGuard.TryDeriveDigest(requirement, out var digest) || !string.Equals(row.Digest, digest, StringComparison.Ordinal)
            || row.Status != "approved" || clock.GetUtcNow() >= row.ExpiresAt)
            return null;
        return row;
    }

    /// <summary>
    /// F6c: a device added to an existing account approves Device-tier steps only after <c>StepUp:NewDeviceApprovalDelay</c>;
    /// one enrolled within <c>StepUp:OnboardingWindow</c> of the account being created is exempt. Null when usable.
    /// </summary>
    public async Task<string?> DeviceNotYetUsableAsync(Guid userId, string deviceId, CancellationToken ct)
    {
        if (await devices.GetAsync(deviceId, ct) is not { } device) return "This authenticator is not enrolled.";
        if (await SelfRegisteredAtAsync(userId, ct) is { } created && device.EnrolledAt - created <= stepUpOptions.Value.OnboardingWindow) return null;
        var usableAt = device.EnrolledAt + stepUpOptions.Value.NewDeviceApprovalDelay;
        return clock.GetUtcNow() >= usableAt ? null
            : $"Your authenticator was added recently. For your safety it can approve this from {usableAt:u}.";
    }

    /// <summary>
    /// When the member created this account themselves (first-party sign-up or invite acceptance), else null. An account created
    /// on someone's behalf (tenant-owned, a tenant's external subject, or the target of a member handoff) gets no onboarding
    /// exemption: its creator may have held the first session (security review R4c).
    /// </summary>
    private async Task<DateTimeOffset?> SelfRegisteredAtAsync(Guid userId, CancellationToken ct)
    {
        if ((await users.GetByIdAsync(userId, ct)).Result is not { OwnerTenantId: null, ExternalUserId: null } user) return null;
        string link = "user:" + userId.ToString("N"), bare = userId.ToString("N");
        var handedOff = await executor.QueryAsync<Persistence.SurrealDb.Models.MemberHandoff>(
            SurrealForge.Client.Query.SurrealQuery<Persistence.SurrealDb.Models.MemberHandoff>.From().Where(h => h.TargetUserId == link || h.TargetUserId == bare).Limit(1), ct);
        return handedOff.Count > 0 ? null : new DateTimeOffset(DateTime.SpecifyKind(user.CreatedDate, DateTimeKind.Utc));
    }

    private ApprovalSpec Spec(Guid userId, string deviceId, string tenant, ActionRun run, MemberStepView step, string idempotency)
        => new(userId.ToString("N"), deviceId, "azoa", null, tenant, DeviceActionKind, Summary(step), DeviceResourceType, step.ApprovalId,
            null, null, null, Detail(run, step), "member-approval:" + step.ApprovalId, Hex32(idempotency) + Hex32(idempotency + "#"));

    /// <summary>
    /// The signed detail: run, step, workflow, version hash, frozen input hash and the digest of the page, plus the node-authored lines.
    /// See conductor/tracks/member-rbac-approval-workflows_20261205/authenticator-approval-contract.md §signed-bytes.
    /// </summary>
    public static JsonObject Detail(ActionRun run, MemberStepView step) => new()
    {
        ["runId"] = run.Id.ToString("N"),
        ["stepId"] = step.NodeId.ToString("N"),
        ["stepKind"] = step.StepKind,
        ["workflowId"] = run.ActionId.ToString("N"),
        ["publishedVersionHash"] = run.PublishedVersionHash ?? string.Empty,
        ["frozenInputHash"] = step.IntentHash,
        ["viewDigest"] = step.Digest,
        ["lines"] = new JsonArray([.. new[] { step.Title }.Concat(step.Facts.Select(fact => $"{fact.Label}: {fact.Value}")).Take(50).Select(line => (JsonNode)JsonValue.Create(line)!)]),
    };

    private static string Summary(MemberStepView step) => AZOA.WebAPI.Helpers.DisplayText.Clean(step.Title, 200);

    private static string Tenant(ActionRun run) => run.ActingTenantId?.ToString("N") ?? ApprovalEnvelope.PlatformTenant;

    private static string Hex32(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

    private static AZOAResult<T> Refuse<T>(string message, string? code = null)
        => code is null ? AZOAResult<T>.Failure(message) : AZOAResult<T>.FailureWithCode(message, code);
}
