// SPDX-License-Identifier: UNLICENSED

using System.Text.RegularExpressions;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Models.Responses;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>Tenant-scoped typed store for non-financial <see cref="TenantRoleAttestation"/> rows.</summary>
public interface ITenantRoleAttestationStore
{
    Task<TenantRoleAttestation?> GetByTenantAndIdAsync(string tenantId, string attestationId, CancellationToken ct);
    Task<IReadOnlyList<TenantRoleAttestation>> ListByTenantAsync(string tenantId, string? userId, CancellationToken ct);
    Task UpsertForTenantAsync(TenantRoleAttestation attestation, CancellationToken ct);
    Task<TenantRoleAttestation?> TryRevokeForTenantAsync(TenantRoleAttestation current, string? reason, DateTimeOffset now, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class SurrealTenantRoleAttestationStore(ISurrealExecutor executor) : ITenantRoleAttestationStore
{
    /// <inheritdoc/>
    public async Task<TenantRoleAttestation?> GetByTenantAndIdAsync(string tenantId, string attestationId, CancellationToken ct)
    {
        var row = await executor.QuerySingleAsync<TenantRoleAttestation>(SurrealQuery<TenantRoleAttestation>.Key(attestationId), ct);
        return row is not null && row.TenantId == tenantId ? row : null;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<TenantRoleAttestation>> ListByTenantAsync(string tenantId, string? userId, CancellationToken ct)
    {
        var query = string.IsNullOrEmpty(userId)
            ? SurrealQuery<TenantRoleAttestation>.From().Where(a => a.TenantId == tenantId)
            : SurrealQuery<TenantRoleAttestation>.From().Where(a => a.TenantId == tenantId && a.UserId == userId);
        return await executor.QueryAsync<TenantRoleAttestation>(query, ct);
    }

    /// <inheritdoc/>
    public async Task UpsertForTenantAsync(TenantRoleAttestation attestation, CancellationToken ct)
    {
        var response = await executor.ExecuteAsync(SurrealWriter.Upsert(attestation), ct);
        response.EnsureAllOk();
    }

    /// <inheritdoc/>
    public async Task<TenantRoleAttestation?> TryRevokeForTenantAsync(
        TenantRoleAttestation current, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        var query = SurrealWriter.UpdateOnly<TenantRoleAttestation>(current.Id)
            .Where(a => a.TenantId == current.TenantId && a.Status == "active" && a.StateVersion == current.StateVersion)
            .Set(a => a.Status, "revoked")
            .Set(a => a.RevokedAt, now)
            .Set(a => a.RevokeReason, reason)
            .Set(a => a.StateVersion, current.StateVersion + 1)
            .Build();
        var response = await executor.ExecuteAsync(query, ct);
        response.EnsureAllOk();
        return response.GetValues<TenantRoleAttestation>(0).FirstOrDefault();
    }
}

/// <summary>Issues, lists and revokes non-financial Tier 1 ecosystem role attestations without invoking <c>IRealValueKycGate</c>.</summary>
public interface ITenantRoleAttestationService
{
    Task<AZOAResult<TenantRoleAttestationResponse>> IssueAsync(Guid tenantId, IssueRoleAttestationRequest request, CancellationToken ct);
    Task<AZOAResult<IReadOnlyList<TenantRoleAttestationResponse>>> ListAsync(
        Guid tenantId, Guid? recipientUserId, string? scope, bool activeOnly, CancellationToken ct);
    Task<AZOAResult<TenantRoleAttestationResponse>> RevokeAsync(
        Guid tenantId, string attestationId, string? reason, CancellationToken ct);
}

/// <inheritdoc/>
public sealed partial class TenantRoleAttestationService(
    ITenantRoleAttestationStore store,
    IOidcStore oidc,
    IConsentManager consents,
    IUserStore users,
    TimeProvider clock) : ITenantRoleAttestationService
{
    private const string DefaultScope = "ecosystem";
    private const int MaxSourceRefLength = 200;
    private const int MaxRevokeReasonLength = 200;

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,64}$")]
    private static partial Regex RolePattern();

    [GeneratedRegex("^[A-Za-z0-9._:/-]{1,128}$")]
    private static partial Regex ScopePattern();

    /// <inheritdoc/>
    public async Task<AZOAResult<TenantRoleAttestationResponse>> IssueAsync(
        Guid tenantId, IssueRoleAttestationRequest request, CancellationToken ct)
    {
        var role = request.Role?.Trim() ?? string.Empty;
        var scope = string.IsNullOrWhiteSpace(request.Scope) ? DefaultScope : request.Scope.Trim();
        var sourceRef = string.IsNullOrWhiteSpace(request.SourceRef) ? null : request.SourceRef.Trim();
        if (!RolePattern().IsMatch(role) || !ScopePattern().IsMatch(scope) || (sourceRef?.Length ?? 0) > MaxSourceRefLength)
            return AZOAResult<TenantRoleAttestationResponse>.FailureWithCode(
                "A valid role (1-64 chars), scope (1-128 chars) and optional sourceRef (<=200 chars) are required.",
                AzoaErrorCodes.InvalidRequest);

        var resolved = await ResolveAuthorizedTargetAsync(tenantId, request, ct);
        if (resolved.Failure is not null) return resolved.Failure;
        var targetUserId = resolved.UserId!.Value;

        var tenantIdN = tenantId.ToString("N");
        var userIdN = targetUserId.ToString("N");
        var attestationId = OidcIds.Hash("role-attestation-v1", tenantIdN, userIdN, scope, role);
        var now = clock.GetUtcNow();

        var existing = await store.GetByTenantAndIdAsync(tenantIdN, attestationId, ct);
        var row = new TenantRoleAttestation
        {
            Id = attestationId,
            TenantId = tenantIdN,
            UserId = userIdN,
            Scope = scope,
            Role = role,
            SourceRef = sourceRef ?? existing?.SourceRef,
            RevokeReason = null,
            Status = "active",
            IssuedAt = existing is { Status: "active" } ? existing.IssuedAt : now,
            RevokedAt = null,
            StateVersion = (existing?.StateVersion ?? 0) + 1,
        };
        await store.UpsertForTenantAsync(row, ct);
        return AZOAResult<TenantRoleAttestationResponse>.Success(ToResponse(row), "Role attestation recorded.");
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<IReadOnlyList<TenantRoleAttestationResponse>>> ListAsync(
        Guid tenantId, Guid? recipientUserId, string? scope, bool activeOnly, CancellationToken ct)
    {
        var tenantIdN = tenantId.ToString("N");
        var userIdN = recipientUserId?.ToString("N");
        var rows = await store.ListByTenantAsync(tenantIdN, userIdN, ct);
        var scopeFilter = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim();

        IReadOnlyList<TenantRoleAttestationResponse> list = rows
            .Where(row => (!activeOnly || row.Status == "active")
                && (scopeFilter is null || string.Equals(row.Scope, scopeFilter, StringComparison.Ordinal)))
            .OrderByDescending(row => row.IssuedAt)
            .Select(ToResponse)
            .ToList();
        return AZOAResult<IReadOnlyList<TenantRoleAttestationResponse>>.Success(list);
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<TenantRoleAttestationResponse>> RevokeAsync(
        Guid tenantId, string attestationId, string? reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(attestationId) || attestationId.Length > 128)
            return AZOAResult<TenantRoleAttestationResponse>.FailureWithCode("Invalid attestation id.", AzoaErrorCodes.InvalidRequest);
        var trimmedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if ((trimmedReason?.Length ?? 0) > MaxRevokeReasonLength)
            return AZOAResult<TenantRoleAttestationResponse>.FailureWithCode("Revoke reason exceeds 200 characters.", AzoaErrorCodes.InvalidRequest);

        var tenantIdN = tenantId.ToString("N");
        var current = await store.GetByTenantAndIdAsync(tenantIdN, attestationId, ct);
        if (current is null)
            return AZOAResult<TenantRoleAttestationResponse>.FailureWithCode("No such role attestation.", AzoaErrorCodes.NotFound);
        if (current.Status == "revoked")
            return AZOAResult<TenantRoleAttestationResponse>.Success(ToResponse(current), "Role attestation already revoked.");

        var updated = await store.TryRevokeForTenantAsync(current, trimmedReason, clock.GetUtcNow(), ct);
        if (updated is null)
        {
            var reloaded = await store.GetByTenantAndIdAsync(tenantIdN, attestationId, ct);
            if (reloaded is { Status: "revoked" })
                return AZOAResult<TenantRoleAttestationResponse>.Success(ToResponse(reloaded), "Role attestation already revoked.");
            return AZOAResult<TenantRoleAttestationResponse>.FailureWithCode("The role attestation changed concurrently; retry.", AzoaErrorCodes.Conflict);
        }

        return AZOAResult<TenantRoleAttestationResponse>.Success(ToResponse(updated), "Role attestation revoked.");
    }

    private async Task<(Guid? UserId, AZOAResult<TenantRoleAttestationResponse>? Failure)> ResolveAuthorizedTargetAsync(
        Guid tenantId, IssueRoleAttestationRequest request, CancellationToken ct)
    {
        var tenantIdN = tenantId.ToString("N");
        var hasClientPair = !string.IsNullOrWhiteSpace(request.ClientId) || !string.IsNullOrWhiteSpace(request.Sub);
        Guid? resolvedFromSub = null;
        string? verifiedClientId = null;

        if (hasClientPair)
        {
            if (string.IsNullOrWhiteSpace(request.ClientId) || string.IsNullOrWhiteSpace(request.Sub))
                return (null, AZOAResult<TenantRoleAttestationResponse>.FailureWithCode(
                    "clientId and sub must be supplied together.", AzoaErrorCodes.InvalidRequest));

            var client = await oidc.GetClientAsync(request.ClientId.Trim(), ct);
            if (client is not { Status: "active" } || client.TenantId != tenantIdN)
                return (null, NotFound());

            var pairwise = await oidc.GetPairwiseBySubAsync(client.Id, request.Sub.Trim(), ct);
            if (pairwise is null || !Guid.TryParseExact(pairwise.UserId, "N", out var subUserGuid))
                return (null, NotFound());

            resolvedFromSub = subUserGuid;
            verifiedClientId = client.Id;
        }

        if (request.RecipientUserId is null && resolvedFromSub is null)
            return (null, AZOAResult<TenantRoleAttestationResponse>.FailureWithCode(
                "Provide recipientUserId or (clientId, sub).", AzoaErrorCodes.InvalidRequest));

        if (request.RecipientUserId is { } explicitUser && resolvedFromSub is { } subUser && explicitUser != subUser)
            return (null, NotFound());

        var targetUserId = request.RecipientUserId ?? resolvedFromSub!.Value;
        if (targetUserId == Guid.Empty)
            return (null, AZOAResult<TenantRoleAttestationResponse>.FailureWithCode("Invalid recipientUserId.", AzoaErrorCodes.InvalidRequest));
        if (targetUserId == tenantId)
            return (null, AZOAResult<TenantRoleAttestationResponse>.FailureWithCode(
                "A role attestation requires a distinct tenant issuer and recipient.", AzoaErrorCodes.InvalidRequest));

        var loaded = await users.GetByIdAsync(targetUserId, ct);
        if (loaded.IsError || loaded.Result is not { IsActive: true })
            return (null, NotFound());

        if (!await HasLiveTenantRelationshipAsync(tenantId, tenantIdN, targetUserId, verifiedClientId, ct))
            return (null, NotFound());

        return (targetUserId, null);
    }

    private async Task<bool> HasLiveTenantRelationshipAsync(
        Guid tenantId, string tenantIdN, Guid userId, string? clientId, CancellationToken ct)
    {
        var userIdN = userId.ToString("N");
        var membership = await oidc.GetMembershipAsync(tenantIdN, userIdN, ct);
        if (membership is { Status: "active" })
        {
            if (clientId is null) return true;
            var consent = await oidc.GetConsentAsync(userIdN, clientId, ct);
            if (consent is { RevokedAt: null }) return true;
        }

        var now = clock.GetUtcNow();
        var grants = await consents.ListForTenantAsync(tenantId, ct);
        return !grants.IsError && (grants.Result ?? []).Any(grant =>
            grant.GrantorUserId == userId
            && grant.Origin is GrantOrigin.Participation or GrantOrigin.UserExplicit
            && grant.RevokedAt is null
            && (grant.ExpiresAt is null || grant.ExpiresAt > now));
    }

    private static AZOAResult<TenantRoleAttestationResponse> NotFound()
        => AZOAResult<TenantRoleAttestationResponse>.FailureWithCode("No such member for this tenant.", AzoaErrorCodes.NotFound);

    private static TenantRoleAttestationResponse ToResponse(TenantRoleAttestation row)
        => new(
            row.Id,
            Guid.ParseExact(row.TenantId, "N"),
            Guid.ParseExact(row.UserId, "N"),
            row.Scope,
            row.Role,
            row.SourceRef,
            row.Status,
            row.IssuedAt,
            row.RevokedAt,
            row.RevokeReason);
}
