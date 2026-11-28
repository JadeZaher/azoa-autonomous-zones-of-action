// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.Oidc;
using Microsoft.IdentityModel.Tokens;
using SurrealForge.Client;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>An active relying-party client as step-up sees it.</summary>
public sealed record StepUpClient(string ClientId, string TenantId, string? WebhookUrl, string DisplayName, string VerifiedDomain);

/// <summary>The only seam between step-up and the oidc-core lane (docs/design/oidc-provider.md §7).</summary>
public interface IStepUpOidcDirectory
{
    /// <summary>The active client with this id, or null when unknown or retired.</summary>
    Task<StepUpClient?> GetActiveClientAsync(string clientId, CancellationToken ct);

    /// <summary>Reverse-maps a pairwise <c>sub</c> to the AZOA user id ("N"), or null.</summary>
    Task<string?> ResolveUserAsync(string clientId, string pairwiseSub, CancellationToken ct);

    /// <summary>True while the user has an active membership of the tenant and an unrevoked consent for the client (leave-site cuts both).</summary>
    Task<bool> HasLiveRelationshipAsync(string clientId, string tenantId, string userId, CancellationToken ct);

    /// <summary>The pairwise <c>sub</c> a client knows this user by, or null when the user never signed in there.</summary>
    Task<string?> GetPairwiseSubAsync(string clientId, string userId, CancellationToken ct);

    /// <summary>The active ES256 credentials of the <c>webhook</c> signing purpose.</summary>
    Task<SigningCredentials> GetWebhookCredentialsAsync(CancellationToken ct);
}

/// <inheritdoc/>
public sealed class StepUpOidcDirectory(ISurrealExecutor executor, IOidcSigningKeyService keys) : IStepUpOidcDirectory
{
    private const string WebhookPurpose = "webhook";

    /// <inheritdoc/>
    public async Task<StepUpClient?> GetActiveClientAsync(string clientId, CancellationToken ct)
    {
        var client = await executor.QuerySingleAsync<OidcClient>(SurrealQuery<OidcClient>.Key(clientId), ct);
        if (client is null || client.Status != "active" || SurrealLink.FromLink(client.TenantId) is not { Length: > 0 } tenant)
            return null;
        return new StepUpClient(clientId, tenant, client.StepUpWebhookUrl, client.DisplayName, client.VerifiedDomain);
    }

    /// <inheritdoc/>
    public async Task<bool> HasLiveRelationshipAsync(string clientId, string tenantId, string userId, CancellationToken ct)
    {
        var membership = await executor.QuerySingleAsync<TenantMembership>(SurrealQuery<TenantMembership>.Key(OidcIds.Hash(tenantId, userId)), ct);
        var consent = await executor.QuerySingleAsync<OidcClientConsent>(SurrealQuery<OidcClientConsent>.Key(OidcIds.Hash(userId, clientId)), ct);
        return membership is { Status: "active" } && consent is { RevokedAt: null };
    }

    /// <inheritdoc/>
    public async Task<string?> ResolveUserAsync(string clientId, string pairwiseSub, CancellationToken ct)
    {
        var rows = await executor.QueryAsync<OidcPairwiseSubject>(
            SurrealQuery<OidcPairwiseSubject>.From().Where(row => row.ClientId == clientId && row.Sub == pairwiseSub).Limit(1), ct);
        return SurrealLink.FromLink(rows.FirstOrDefault()?.UserId);
    }

    /// <inheritdoc/>
    public async Task<string?> GetPairwiseSubAsync(string clientId, string userId, CancellationToken ct)
    {
        var rows = await executor.QueryAsync<OidcPairwiseSubject>(
            SurrealQuery<OidcPairwiseSubject>.From().Where(row => row.ClientId == clientId && row.UserId == userId).Limit(1), ct);
        return rows.FirstOrDefault()?.Sub;
    }

    /// <inheritdoc/>
    public Task<SigningCredentials> GetWebhookCredentialsAsync(CancellationToken ct)
        => keys.GetActiveSigningCredentialsAsync(WebhookPurpose, ct);
}
