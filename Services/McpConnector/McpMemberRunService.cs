using System.Security.Claims;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Actions;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>A step an assistant-started run is waiting for the member to complete.</summary>
public sealed record MemberStepView(Guid ExecutionId, Guid NodeId, string StepName, string StepKind, string WhatHappens,
    long ExpectedVersion, string IntentHash);

/// <summary>The member's page for one run: what it is waiting for.</summary>
public sealed record MemberRunView(Guid RunId, string WorkflowName, string Status, IReadOnlyList<MemberStepView> WaitingForYou);

/// <summary>A pending "run another publisher's workflow" request.</summary>
public sealed record RunConfirmationView(string ConfirmationId, string WorkflowName, string PublisherName, string VersionHash,
    string Status, IReadOnlyList<string> StepKinds, IReadOnlyList<string> AsksYouFirst);

/// <summary>
/// The member-side completion of what a connector-started run cannot do itself (parked member steps, and the one-time start of a
/// workflow someone else published). First-party session only; see Services/McpConnector/AGENTS.md §run-policy.
/// </summary>
public sealed class McpMemberRunService(
    IActionManager actions, IActionNodeExecutionStore executions, ActionSigningAuthorizationService authorization,
    IMcpGrantStore grants, IUserStore users, TimeProvider clock)
{
    /// <summary>Path of the member page for a run, relative to the web app.</summary>
    public static string RunPath(Guid runId) => $"/runs/{runId}";

    /// <summary>Path of the member page for a start confirmation.</summary>
    public static string ConfirmationPath(string confirmationId) => $"/runs/confirm/{confirmationId}";

    /// <summary>Confirmation id bound to member + workflow + exact published version.</summary>
    public static string ConfirmationId(Guid userId, Guid actionId, string versionHash)
        => OidcIds.Hash("mcp-run-confirmation-v1", userId.ToString("N"), actionId.ToString("N"), versionHash);

    public async Task<MemberRunView?> GetRunAsync(Guid userId, Guid runId, CancellationToken ct)
    {
        if (await actions.GetRunAsync(runId, userId) is not { IsError: false, Result: { } run } || run.UserId != userId) return null;
        var action = run.DefinitionSnapshotJson is not null ? ActionRunSnapshot.Read(run) : (await actions.GetAsync(run.ActionId, userId)).Result;
        var steps = (await executions.GetByRunIdAsync(runId, ct)).Result ?? [];
        var waiting = steps
            .Where(step => step.RecoveryState is McpRunPolicy.NeedsMemberAction or "NeedsParticipantAuthorization" && step.FrozenInput is not null
                && step.SigningAuthorityJson is null && step.State is ActionNodeState.Pending or ActionNodeState.Running)
            .Select(step =>
            {
                var node = action?.Nodes.FirstOrDefault(candidate => candidate.Id == step.NodeId);
                return new MemberStepView(step.Id, step.NodeId, node?.Name ?? "step", node?.NodeType.ToString() ?? "Unknown",
                    Describe(node?.NodeType), step.Version, CanonicalJson.HashCanonical(step.FrozenInput!));
            }).ToList();
        return new MemberRunView(run.Id, action?.Name ?? "workflow", run.Status.ToString(), waiting);
    }

    /// <summary>Completes one waiting step with the member's own first-party consent; the run then continues.</summary>
    public async Task<AZOAResult<ActionSigningAuthorizationReceipt>> CompleteStepAsync(Guid userId, Guid runId, Guid executionId, ClaimsPrincipal member, CancellationToken ct)
    {
        if (await GetRunAsync(userId, runId, ct) is not { } view || view.WaitingForYou.FirstOrDefault(step => step.ExecutionId == executionId) is not { } step)
            return AZOAResult<ActionSigningAuthorizationReceipt>.Failure("This step is not waiting for you.");
        return await authorization.AuthorizeAsync(executionId, new ActionSigningAuthorizationRequest(Guid.NewGuid(), step.ExpectedVersion, step.IntentHash,
            $"Member completed {step.StepKind} step \"{step.StepName}\" of an assistant-started run on the node."), member, ct);
    }

    /// <summary>Stops the run instead.</summary>
    public async Task<bool> CancelRunAsync(Guid userId, Guid runId, CancellationToken ct)
        => await GetRunAsync(userId, runId, ct) is not null
           && !(await actions.MarkRunFailedAsync(runId, "Cancelled by the member instead of completing a step the assistant could not do.", userId)).IsError;

    /// <summary>The confirmation the member must give before another publisher's workflow version starts for them.</summary>
    public async Task<McpRunConfirmation> RequestConfirmationAsync(Guid userId, ActionDefinition action, string versionHash, string grantId, CancellationToken ct)
        => await grants.GetOrCreateConfirmationAsync(new McpRunConfirmation
        {
            Id = ConfirmationId(userId, action.Id, versionHash),
            UserId = userId.ToString("N"),
            ActionId = action.Id.ToString("N"),
            PublishedVersionHash = versionHash,
            ActionName = action.Name,
            PublisherId = action.UserId.ToString("N"),
            GrantId = grantId,
            CreatedAt = clock.GetUtcNow(),
        }, ct);

    public async Task<RunConfirmationView?> GetConfirmationAsync(Guid userId, string confirmationId, CancellationToken ct)
    {
        if (await grants.GetConfirmationAsync(confirmationId, ct) is not { } row || row.UserId != userId.ToString("N")) return null;
        var action = (await actions.GetAsync(Guid.ParseExact(row.ActionId, "N"), userId)).Result;
        var publisher = (await users.GetByIdAsync(Guid.ParseExact(row.PublisherId, "N"), ct)).Result?.Username ?? "another member";
        var kinds = action?.Nodes.Select(node => node.NodeType).Distinct().ToList() ?? [];
        return new RunConfirmationView(row.Id, row.ActionName, publisher, row.PublishedVersionHash, row.Status,
            kinds.Select(kind => kind.ToString()).ToList(),
            kinds.Where(kind => McpRunPolicy.Classify(kind) == McpStepClass.Member).Select(kind => Describe(kind)).ToList());
    }

    public async Task<bool> DecideAsync(Guid userId, string confirmationId, bool confirm, CancellationToken ct)
        => await grants.GetConfirmationAsync(confirmationId, ct) is { } row && row.UserId == userId.ToString("N")
           && await grants.DecideConfirmationAsync(confirmationId, confirm ? "confirmed" : "declined", clock.GetUtcNow(), ct);

    /// <summary>Plain words for what a member step does when the member completes it.</summary>
    public static string Describe(ActionNodeType? type) => type switch
    {
        ActionNodeType.WalletCreate => "Creates a wallet in your account.",
        ActionNodeType.WalletUpdate => "Changes one of your wallets.",
        ActionNodeType.WalletDelete => "Deletes one of your wallets.",
        ActionNodeType.WalletSetDefault => "Changes which wallet is your default.",
        ActionNodeType.LoanOpen => "Opens a loan or invoice ledger in your account.",
        ActionNodeType.LoanRepaymentRecord => "Records a payment against one of your ledgers.",
        ActionNodeType.GovernanceVote => "Casts a governance vote as you.",
        ActionNodeType.GovernanceProposalCreate => "Creates a governance proposal as you.",
        ActionNodeType.HolonUpdate or ActionNodeType.HolonDelete or ActionNodeType.HolonMoveSubtree or ActionNodeType.HolonClone
            or ActionNodeType.HolonCompose or ActionNodeType.HolonPropagate or ActionNodeType.HolonInteract => "Changes records in your account.",
        null => "A step of this workflow.",
        _ when McpRunPolicy.Classify(type.Value) == McpStepClass.Member => "Signs or moves value, or changes your account.",
        _ => "Reads or computes; nothing in your account changes.",
    };
}
