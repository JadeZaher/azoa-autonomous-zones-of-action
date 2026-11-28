
namespace AZOA.WebAPI.Services.Oidc;

/// <inheritdoc/>
public sealed class OidcTenantRoleDirectory(IServiceScopeFactory scopes) : ITenantRoleDirectory
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>?> GetActiveRolesAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var membership = await scope.ServiceProvider.GetRequiredService<IOidcStore>()
            .GetMembershipAsync(tenantId.ToString("N"), userId.ToString("N"), ct);
        return membership is { Status: "active" } ? membership.Roles : null;
    }
}
