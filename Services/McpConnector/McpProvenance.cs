using AZOA.WebAPI.Interfaces.Stores;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>Marks a workflow with the connection that published it ("published via host on date"); shown on the node.</summary>
public static class McpProvenance
{
    public const string ViaKey = "mcp.published_via";
    public const string AtKey = "mcp.published_at";
    public const string GrantKey = "mcp.grant_id";

    /// <summary>Stamps the member's own draft before it is published; false when it is not theirs or cannot be saved.</summary>
    public static async Task<bool> StampAsync(IServiceProvider services, Guid actionId, Guid userId, string grantId, CancellationToken ct)
    {
        var store = services.GetRequiredService<IActionStore>();
        if ((await store.GetActionAsync(actionId, ct)).Result is not { } action || action.UserId != userId) return false;
        var grant = await services.GetRequiredService<IMcpGrantStore>().GetGrantAsync(grantId, ct);
        action.Metadata[ViaKey] = grant?.ClientHost ?? "an MCP client";
        action.Metadata[AtKey] = services.GetRequiredService<TimeProvider>().GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        action.Metadata[GrantKey] = grantId;
        return !(await store.UpsertActionAsync(action, ct)).IsError;
    }
}
