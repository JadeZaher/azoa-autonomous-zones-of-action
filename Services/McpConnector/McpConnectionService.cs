using AZOA.WebAPI.Models.Oidc;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>The member's own view of connected MCP clients, their standing run authorisations, and revocation.</summary>
public sealed class McpConnectionService(IMcpGrantStore grants, AZOA.WebAPI.Interfaces.Managers.IActionManager actions, TimeProvider clock)
{
    /// <summary>Live grants, newest first, each with its live "always allow this version" authorisations.</summary>
    public async Task<IReadOnlyList<ConnectorGrantView>> ListAsync(Guid userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var views = new List<ConnectorGrantView>();
        var mine = (await actions.GetByUserAsync(userId)).Result?.ToList() ?? [];
        foreach (var grant in await grants.ListLiveGrantsAsync(userId.ToString("N"), now, ct))
        {
            var standing = (await grants.ListConfirmationsByGrantAsync(grant.Id, ct))
                .Where(row => row is { Status: "confirmed", Kind: "standing" } && row.ExpiresAt > now && row.UserId == grant.UserId)
                .Select(row => new StandingRunView(row.Id, row.ActionName, row.PublishedVersionHash, row.ExpiresAt)).ToList();
            views.Add(new ConnectorGrantView(grant.Id, McpClientRules.CleanName(grant.ClientName), grant.ClientHost, grant.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                grant.CreatedAt, grant.LastUsedAt, grant.ExpiresAt, standing,
                mine.Where(action => action.Metadata.TryGetValue(McpProvenance.GrantKey, out var via) && via == grant.Id)
                    .Select(action => new PublishedWorkflowView(action.Id, action.Name, action.Status.ToString(), action.Metadata.GetValueOrDefault(McpProvenance.AtKey))).ToList()));
        }
        return views;
    }

    /// <summary>Ends the grant and voids its standing authorisations. False when not the member's.</summary>
    public async Task<bool> RevokeAsync(Guid userId, string grantId, CancellationToken ct)
    {
        if (await grants.GetGrantAsync(grantId, ct) is not { } grant || grant.UserId != userId.ToString("N")) return false;
        var now = clock.GetUtcNow();
        await grants.RevokeGrantAsync(grant.Id, "member", now, ct);
        foreach (var row in (await grants.ListConfirmationsByGrantAsync(grant.Id, ct)).Where(row => row.Status == "confirmed"))
            await grants.RevokeConfirmationAsync(row.Id, now, ct);
        return true;
    }

    /// <summary>Withdraws one standing authorisation of the member's grant.</summary>
    public async Task<bool> RevokeStandingAsync(Guid userId, string grantId, string confirmationId, CancellationToken ct)
        => await grants.GetConfirmationAsync(confirmationId, ct) is { } row && row.UserId == userId.ToString("N") && row.GrantId == grantId
           && await grants.RevokeConfirmationAsync(confirmationId, clock.GetUtcNow(), ct);
}
