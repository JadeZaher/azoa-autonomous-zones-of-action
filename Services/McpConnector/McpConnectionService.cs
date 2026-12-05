using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.Oidc;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>The member's own view of connected MCP clients, and revocation.</summary>
public sealed class McpConnectionService(IMcpGrantStore grants, IOidcStore oidc, TimeProvider clock)
{
    /// <summary>Live grants, newest first.</summary>
    public async Task<IReadOnlyList<ConnectorGrantView>> ListAsync(Guid userId, CancellationToken ct)
        => (await grants.ListLiveGrantsAsync(userId.ToString("N"), clock.GetUtcNow(), ct))
            .Select(grant => new ConnectorGrantView(grant.Id, grant.ClientName, grant.ClientHost,
                grant.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries), grant.CreatedAt, grant.LastUsedAt, grant.ExpiresAt))
            .ToList();

    /// <summary>Ends the grant: its refresh tokens stop working at once and its access tokens on their next request. False when not the member's.</summary>
    public async Task<bool> RevokeAsync(Guid userId, string grantId, CancellationToken ct)
    {
        var userIdN = userId.ToString("N");
        if (await grants.GetGrantAsync(grantId, ct) is not { } grant || grant.UserId != userIdN) return false;
        var now = clock.GetUtcNow();
        await grants.RevokeGrantAsync(grant.Id, "member", now, ct);
        await oidc.RevokeConsentAsync(userIdN, grant.ClientId, now, ct);
        return true;
    }
}
