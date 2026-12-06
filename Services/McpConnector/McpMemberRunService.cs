using System.Security.Claims;
using System.Text.Json;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>A step waiting for the member: node-authored title and facts first; the author's label is secondary.</summary>
public sealed record MemberStepView(Guid ExecutionId, Guid NodeId, string StepKind, string Title, IReadOnlyList<StepFact> Facts,
    bool Approvable, string Digest, string AuthorStepName, long ExpectedVersion, string IntentHash);

/// <summary>Which connection started a run, and when.</summary>
public sealed record AskedBy(string ClientName, string ClientHost);

/// <summary>The member's page for one run.</summary>
public sealed record MemberRunView(Guid RunId, string Status, DateTime StartedAt, AskedBy? StartedBy, string AuthorWorkflowName,
    IReadOnlyList<MemberStepView> WaitingForYou);

/// <summary>A pending or decided "run another member's workflow" request, described from the confirmed version.</summary>
public sealed record RunConfirmationView(string ConfirmationId, string Status, string Kind, DateTimeOffset ExpiresAt, bool StillPublished,
    string PublisherName, string VersionHash, AskedBy? AskedBy, IReadOnlyList<string> StepKinds, IReadOnlyList<string> PausesForYou,
    string AuthorWorkflowName);

/// <summary>What stopping a run came to.</summary>
public enum StopOutcome { NotFound, Stopped, NotStoppable }

/// <summary>Outcome of asking whether another member's workflow may start for this connection.</summary>
public sealed record ConfirmationDecision(bool Allowed, McpRunConfirmation? Pending, string? Refusal);

/// <summary>
/// The member-side completion of what a connector-started run cannot do: parked member steps (digest-bound approval) and
/// the start of another member's workflow (per-run or standing confirmation). First-party session only; see
/// Services/McpConnector/AGENTS.md §approval and §run-policy.
/// </summary>
public sealed class McpMemberRunService(
    IActionManager actions, IActionNodeExecutionStore executions, ActionSigningAuthorizationService authorization,
    IMcpGrantStore grants, IUserStore users, McpStepRenderer renderer, McpBudget budget, TimeProvider clock)
{
    public static readonly TimeSpan OnceLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan StandingLifetime = TimeSpan.FromDays(30);
    public const int MaxPendingPerGrant = 5;
    public const int RequestsPerGrantPerHour = 10;

    public static string RunPath(Guid runId) => $"/runs/{runId}";

    public static string ConfirmationPath(string confirmationId) => $"/runs/confirm/{confirmationId}";

    /// <summary>The connector grant a run was started under, or null for a run started any other way.</summary>
    public static string? GrantOf(ActionRun run)
        => run.AuthenticationWitnessJson is null ? null : JsonSerializer.Deserialize<SigningCredentialWitness>(run.AuthenticationWitnessJson)?.McpGrantId;

    public async Task<MemberRunView?> GetRunAsync(Guid userId, Guid runId, CancellationToken ct)
    {
        if (await actions.GetRunAsync(runId, userId) is not { IsError: false, Result: { } run } || run.UserId != userId) return null;
        var action = run.DefinitionSnapshotJson is not null ? ActionRunSnapshot.Read(run) : (await actions.GetAsync(run.ActionId, userId)).Result;
        var steps = (await executions.GetByRunIdAsync(runId, ct)).Result ?? [];
        var waiting = new List<MemberStepView>();
        foreach (var step in steps.Where(step => step.RecoveryState == McpRunPolicy.NeedsMemberAction
                     && step.FrozenInput is not null && step.SigningAuthorityJson is null && step.State is ActionNodeState.Pending or ActionNodeState.Running))
        {
            var node = action?.Nodes.FirstOrDefault(candidate => candidate.Id == step.NodeId);
            var kind = node?.NodeType;
            var intentHash = CanonicalJson.HashCanonical(step.FrozenInput!);
            var rendered = kind is { } known ? await renderer.RenderAsync(userId, known, step.FrozenInput!) : RenderedStep.Undescribable;
            waiting.Add(new MemberStepView(step.Id, step.NodeId, kind?.ToString() ?? "Unknown", rendered.Title, rendered.Facts, rendered.Approvable,
                kind is { } k ? McpStepRenderer.Digest(run.Id, step.NodeId, k, intentHash, rendered) : string.Empty,
                node?.Name ?? string.Empty, step.Version, intentHash));
        }
        return new MemberRunView(run.Id, run.Status.ToString(), run.StartedAt, await AskedByAsync(GrantOf(run), ct), action?.Name ?? string.Empty, waiting);
    }

    /// <summary>
    /// The one completion path for a parked member step: the digest must equal the one the member's page showed (recomputed from the
    /// current frozen input now), the step must be describable, and the credential must be the member's own first-party login.
    /// </summary>
    public async Task<AZOAResult<ActionSigningAuthorizationReceipt>> CompleteStepAsync(Guid userId, Guid runId, Guid executionId, string? digest,
        ClaimsPrincipal member, CancellationToken ct)
    {
        if (await GetRunAsync(userId, runId, ct) is not { } view || view.WaitingForYou.FirstOrDefault(step => step.ExecutionId == executionId) is not { } step)
            return AZOAResult<ActionSigningAuthorizationReceipt>.Failure("This step is not waiting for you.");
        if (!step.Approvable) return AZOAResult<ActionSigningAuthorizationReceipt>.Failure("This step cannot be described, so it cannot be approved here.");
        if (string.IsNullOrEmpty(digest) || !string.Equals(digest, step.Digest, StringComparison.Ordinal))
            return AZOAResult<ActionSigningAuthorizationReceipt>.Failure("The step changed since this page was shown. Reload it and check again.");
        return await authorization.AuthorizeAsync(executionId, new ActionSigningAuthorizationRequest(Guid.NewGuid(), step.ExpectedVersion, step.IntentHash,
            $"digest:{step.Digest} Member approved {step.StepKind} on the node: {(step.Title.Length > 300 ? step.Title[..300] : step.Title)}"), member, ct, memberApproval: true);
    }

    /// <summary>
    /// The member stops their run from the approval page: unfinished steps (a parked one included) are cancelled and never executed.
    /// First-party session only (the controller policy); another member's run is "not found". Writes one audit row for a connector run.
    /// </summary>
    public async Task<StopOutcome> CancelRunAsync(Guid userId, Guid runId, CancellationToken ct)
    {
        if (await actions.GetRunAsync(runId, userId) is not { IsError: false, Result: { } run } || run.UserId != userId) return StopOutcome.NotFound;
        var stopped = await actions.StopRunAsync(runId, "Stopped by the member from the approval page.", userId);
        if (stopped.IsError) return StopOutcome.NotStoppable;
        if (GrantOf(run) is { } grantId && await grants.GetGrantAsync(grantId, ct) is { } grant)
            await grants.AppendAuditAsync(new McpToolAudit
            {
                Id = Guid.NewGuid().ToString("N"), UserId = userId.ToString("N"), ClientId = grant.ClientId, GrantId = grantId,
                Tool = "member_stop_run", Target = runId.ToString("N"), Outcome = "ok", ConfirmedBy = "member",
            }, ct);
        return StopOutcome.Stopped;
    }

    /// <summary>
    /// Whether another member's workflow version may start for this grant now: a standing pre-authorisation, or a confirmed one-run
    /// confirmation (spent here). Otherwise returns the live pending request, or creates one (at most five per grant, ten per hour).
    /// </summary>
    public async Task<ConfirmationDecision> RequestConfirmationAsync(Guid userId, ActionDefinition action, string versionHash, string grantId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var mine = (await grants.ListConfirmationsByGrantAsync(grantId, ct)).Where(row => row.UserId == userId.ToString("N") && row.ExpiresAt > now).ToList();
        var match = mine.Where(row => row.ActionId == action.Id.ToString("N") && row.PublishedVersionHash == versionHash).ToList();
        if (match.Any(row => row is { Status: "confirmed", Kind: "standing" })) return new(true, null, null);
        foreach (var once in match.Where(row => row is { Status: "confirmed", Kind: "once" }))
            if (await grants.TryUseConfirmationAsync(once.Id, now, ct)) return new(true, null, null);
        if (match.FirstOrDefault(row => row.Status == "pending") is { } pending) return new(false, pending, null);
        if (mine.Count(row => row.Status == "pending") >= MaxPendingPerGrant || !budget.TryTake("confirm:grant:" + grantId, RequestsPerGrantPerHour, TimeSpan.FromHours(1)))
            return new(false, null, "Too many run requests are waiting for the member. Ask them to answer the open ones first.");
        var row = new McpRunConfirmation
        {
            Id = OidcIds.RandomToken(24),
            UserId = userId.ToString("N"),
            ActionId = action.Id.ToString("N"),
            PublishedVersionHash = versionHash,
            ActionName = action.Name,
            PublisherId = action.UserId.ToString("N"),
            GrantId = grantId,
            Kind = "once",
            CreatedAt = now,
            ExpiresAt = now + OnceLifetime,
        };
        await grants.CreateConfirmationAsync(row, ct);
        return new(false, row, null);
    }

    /// <summary>Describes the CONFIRMED version: steps and pauses come from the definition whose published hash is the confirmed one.</summary>
    public async Task<RunConfirmationView?> GetConfirmationAsync(Guid userId, string confirmationId, CancellationToken ct)
    {
        if (await grants.GetConfirmationAsync(confirmationId, ct) is not { } row || row.UserId != userId.ToString("N")) return null;
        var action = (await actions.GetAsync(Guid.ParseExact(row.ActionId, "N"), userId)).Result;
        var current = action is { Status: ActionStatus.Active } && action.PublishedVersionHash == row.PublishedVersionHash;
        var kinds = current ? action!.Nodes.Select(node => node.NodeType).Distinct().ToList() : [];
        var publisher = (await users.GetByIdAsync(Guid.ParseExact(row.PublisherId, "N"), ct)).Result?.Username ?? "an unknown member";
        return new RunConfirmationView(row.Id, row.Status, row.Kind, row.ExpiresAt, current, publisher, row.PublishedVersionHash,
            await AskedByAsync(row.GrantId, ct), kinds.Select(kind => kind.ToString()).ToList(),
            kinds.Where(kind => McpRunPolicy.Classify(kind) == McpStepClass.Member).Select(kind => kind.ToString()).ToList(), row.ActionName);
    }

    /// <summary>Confirm (this run only, or always for this version and this connection) or decline. Only while the version is still published.</summary>
    public async Task<bool> DecideAsync(Guid userId, string confirmationId, bool confirm, bool always, CancellationToken ct)
    {
        if (await GetConfirmationAsync(userId, confirmationId, ct) is not { Status: "pending" } view || (confirm && !view.StillPublished)) return false;
        var now = clock.GetUtcNow();
        return await grants.DecideConfirmationAsync(confirmationId, confirm ? "confirmed" : "declined", confirm && always ? "standing" : "once",
            confirm && always ? now + StandingLifetime : view.ExpiresAt, now, ct);
    }

    private async Task<AskedBy?> AskedByAsync(string? grantId, CancellationToken ct)
        => grantId is not null && await grants.GetGrantAsync(grantId, ct) is { } grant ? new AskedBy(McpClientRules.CleanName(grant.ClientName), grant.ClientHost) : null;
}
