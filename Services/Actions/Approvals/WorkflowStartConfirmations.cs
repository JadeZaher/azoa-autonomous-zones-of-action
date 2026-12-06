using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Actions;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.McpConnector;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>Which connection asked, and when.</summary>
public sealed record AskedBy(string ClientName, string ClientHost);

/// <summary>A pending or decided "run another member's workflow" request, described from the confirmed version.</summary>
public sealed record RunConfirmationView(string ConfirmationId, string Status, string Kind, DateTimeOffset ExpiresAt, bool StillPublished,
    string PublisherName, string VersionHash, AskedBy? AskedBy, IReadOnlyList<string> StepKinds, IReadOnlyList<string> PausesForYou,
    string AuthorWorkflowName);

/// <summary>Outcome of asking whether another member's workflow may start for this delegated credential.</summary>
public sealed record ConfirmationDecision(bool Allowed, McpRunConfirmation? Pending, string? Refusal);

/// <summary>
/// Start confirmation for a non-owned workflow started by a delegated credential (spec §E rule 3): bound to member, workflow,
/// published version hash and the asking grant; once (15 min, spent by the run) or standing (30 days, revocable).
/// Rows live in <c>mcp_run_confirmation</c>. See Services/Actions/Approvals/AGENTS.md §start-confirmation.
/// </summary>
public sealed class WorkflowStartConfirmations(IActionStore actions, IMcpGrantStore grants, IUserStore users, McpBudget budget, TimeProvider clock)
{
    public static readonly TimeSpan OnceLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan StandingLifetime = TimeSpan.FromDays(30);
    public const int MaxPendingPerGrant = 5;
    public const int RequestsPerGrantPerHour = 10;
    public const string ConfirmationRequired = "MEMBER_CONFIRMATION_REQUIRED";
    public const string ConfirmationLimit = "MEMBER_CONFIRMATION_LIMIT";

    /// <summary>
    /// Allowed when a standing confirmation matches or a confirmed one-run confirmation is spent now; otherwise the live pending
    /// request, or a new one (at most five pending per grant, ten new per hour).
    /// </summary>
    public async Task<ConfirmationDecision> RequestAsync(Guid userId, ActionDefinition action, string versionHash, string grantId, CancellationToken ct)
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

    /// <summary>The live pending request for this (member, workflow, version, grant), if any.</summary>
    public async Task<McpRunConfirmation?> PendingAsync(Guid userId, Guid actionId, string versionHash, string grantId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return (await grants.ListConfirmationsByGrantAsync(grantId, ct)).FirstOrDefault(row => row.UserId == userId.ToString("N")
            && row.ActionId == actionId.ToString("N") && row.PublishedVersionHash == versionHash && row.Status == "pending" && row.ExpiresAt > now);
    }

    /// <summary>Describes the CONFIRMED version: steps and pauses come from the definition whose published hash is the confirmed one.</summary>
    public async Task<RunConfirmationView?> GetAsync(Guid userId, string confirmationId, CancellationToken ct)
    {
        if (await grants.GetConfirmationAsync(confirmationId, ct) is not { } row || row.UserId != userId.ToString("N")) return null;
        var action = (await actions.GetActionAsync(Guid.ParseExact(row.ActionId, "N"))).Result;
        var current = action is { Status: ActionStatus.Active } && action.PublishedVersionHash == row.PublishedVersionHash;
        var kinds = current ? action!.Nodes.Select(node => node.NodeType).Distinct().ToList() : [];
        var publisher = (await users.GetByIdAsync(Guid.ParseExact(row.PublisherId, "N"), ct)).Result?.Username is { } name ? AZOA.WebAPI.Helpers.DisplayText.Clean(name) : "an unknown member";
        return new RunConfirmationView(row.Id, row.Status, row.Kind, row.ExpiresAt, current, publisher, row.PublishedVersionHash,
            await AskedByAsync(row.GrantId, ct), kinds.Select(kind => kind.ToString()).ToList(),
            kinds.Where(kind => ActionStepPolicy.Classify(kind) == ActionStepClass.Member).Select(kind => kind.ToString()).ToList(), AZOA.WebAPI.Helpers.DisplayText.Clean(row.ActionName));
    }

    /// <summary>Confirm (this run only, or always for this version and this connection) or decline. Only while the version is still published.</summary>
    public async Task<bool> DecideAsync(Guid userId, string confirmationId, bool confirm, bool always, CancellationToken ct)
    {
        if (await GetAsync(userId, confirmationId, ct) is not { Status: "pending" } view || (confirm && !view.StillPublished)) return false;
        var now = clock.GetUtcNow();
        return await grants.DecideConfirmationAsync(confirmationId, confirm ? "confirmed" : "declined", confirm && always ? "standing" : "once",
            confirm && always ? now + StandingLifetime : view.ExpiresAt, now, ct);
    }

    /// <summary>The connection a grant id names, as the member sees it.</summary>
    public async Task<AskedBy?> AskedByAsync(string? grantId, CancellationToken ct)
        => grantId is not null && await grants.GetGrantAsync(grantId, ct) is { } grant ? new AskedBy(McpClientRules.CleanName(grant.ClientName), grant.ClientHost) : null;
}

/// <summary>Node web paths of the member's "Action required" pages (old /runs/* links redirect here).</summary>
public static class MemberApprovalLinks
{
    public static string RunPath(Guid runId) => $"/approvals/runs/{runId}";

    public static string ConfirmationPath(string confirmationId) => $"/approvals/start/{confirmationId}";
}
