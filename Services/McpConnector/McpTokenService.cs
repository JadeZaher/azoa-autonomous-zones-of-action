using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.Oidc;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>A validated MCP access token: the member and grant it names, and the principal tool handlers act as.</summary>
public sealed record McpAccess(Guid UserId, McpGrant Grant, IReadOnlySet<string> Scopes, ClaimsPrincipal Principal, DateTimeOffset ExpiresAt);

/// <summary>Issues, rotates and validates the third token kind, <c>mcp_access</c>; see Services/McpConnector/AGENTS.md §tokens.</summary>
public interface IMcpTokenService
{
    /// <summary>Exchange of an already spent, verified authorization code that names the MCP resource.</summary>
    Task<OidcTokenOutcome> IssueFromCodeAsync(OidcAuthorizationCode code, AZOA.WebAPI.Interfaces.IUser user, OidcTokenRequest request, CancellationToken ct);

    /// <summary><c>grant_type=refresh_token</c>: single use, rotates, a replay revokes the whole grant.</summary>
    Task<OidcTokenOutcome> RefreshAsync(OidcTokenRequest request, CancellationToken ct);

    /// <summary>Null for anything but a live <c>mcp_access</c> token for this resource whose grant and member are still good.</summary>
    Task<McpAccess?> ValidateAccessAsync(string token, CancellationToken ct);

    /// <summary>A replayed authorization code: revokes the grant its first exchange produced, if any.</summary>
    Task RevokeForCodeAsync(string codeId, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class McpTokenService(
    IMcpGrantStore grants, IUserStore users, IOidcSigningKeyService keys, IMcpClientDirectory clients, IPairwiseSubjectService pairwise,
    IOidcStore oidcStore, IConfiguration configuration,
    IOptions<McpConnectorOptions> options, IOptions<OidcOptions> oidc, TimeProvider clock, ILogger<McpTokenService> logger,
    McpBudget? budget = null) : IMcpTokenService
{
    private const string AccessTokenType = "at+jwt";
    private static readonly JsonWebTokenHandler Handler = new() { MapInboundClaims = false };

    /// <inheritdoc/>
    public async Task<OidcTokenOutcome> IssueFromCodeAsync(OidcAuthorizationCode code, AZOA.WebAPI.Interfaces.IUser user, OidcTokenRequest request, CancellationToken ct)
    {
        var connector = options.Value;
        if (!connector.Enabled || !connector.IsResource(code.Resource) || (request.Resource is not null && !connector.IsResource(request.Resource)))
            return OidcTokenOutcome.Fail("invalid_target", "resource must be this node's MCP URL.");

        var now = clock.GetUtcNow();
        var client = await clients.DescribeAsync(code.ClientId, ct);
        var grant = new McpGrant
        {
            Id = OidcIds.RandomToken(24),
            UserId = code.UserId,
            ClientId = code.ClientId,
            ClientName = client.Name,
            ClientHost = client.Host,
            Resource = connector.Resource,
            Scope = code.Scope,
            CodeId = code.Id,
            CreatedAt = now,
            ExpiresAt = now + connector.RefreshAbsoluteLifetime,
        };
        await grants.CreateGrantAsync(grant, ct);
        // A replay that raced this exchange revoked the code after our CAS; it must take the grant down with it.
        if (await oidcStore.GetCodeAsync(code.Id, ct) is not { RevokedAt: null })
        {
            await grants.RevokeGrantAsync(grant.Id, "code_reuse", now, ct);
            return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);
        }
        return await IssueAsync(grant, user.Id, Effective(grant, user), now, ct);
    }

    /// <inheritdoc/>
    public async Task RevokeForCodeAsync(string codeId, CancellationToken ct)
    {
        if (await grants.GetGrantByCodeAsync(codeId, ct) is { } grant)
            await grants.RevokeGrantAsync(grant.Id, "code_reuse", clock.GetUtcNow(), ct);
    }

    /// <summary>
    /// What the member may hold right now: the stored grant, minus <c>dapp:develop</c> once the developer role is gone and minus
    /// <c>action:execute</c> once the node is no longer a test posture. Evaluated on every refresh and every /mcp request.
    /// </summary>
    private HashSet<string> Effective(McpGrant grant, AZOA.WebAPI.Interfaces.IUser user)
    {
        var scopes = Scopes(grant.Scope);
        if (!AzoaDappRoles.CanDevelop(user.DappRole)) scopes.Remove(McpClaims.ScopeDevelop);
        if (!AZOA.WebAPI.Services.OperatorAttestation.OperatorAttestationPosture.Evaluate(configuration).Allowed) scopes.Remove(McpClaims.ScopeExecute);
        return scopes;
    }

    /// <inheritdoc/>
    public async Task<OidcTokenOutcome> RefreshAsync(OidcTokenRequest request, CancellationToken ct)
    {
        var connector = options.Value;
        if (!connector.Enabled) return OidcTokenOutcome.Fail(OidcErrors.UnsupportedGrantType);
        if (string.IsNullOrEmpty(request.ClientId)) return OidcTokenOutcome.Fail(OidcErrors.InvalidClient, status: 401);
        if (!string.IsNullOrEmpty(request.ClientSecret)) return OidcTokenOutcome.Fail(OidcErrors.InvalidClient, "Connector clients are public.", 401);
        if (request.Resource is not null && !connector.IsResource(request.Resource))
            return OidcTokenOutcome.Fail("invalid_target", "resource must be this node's MCP URL.");
        if (string.IsNullOrEmpty(request.RefreshToken)) return OidcTokenOutcome.Fail(OidcErrors.InvalidRequest, "refresh_token is required.");

        var now = clock.GetUtcNow();
        var tokenId = OidcIds.CodeId(request.RefreshToken);
        if (await grants.GetRefreshAsync(tokenId, ct) is not { } row
            || await grants.GetGrantAsync(row.GrantId, ct) is not { } grant
            || !string.Equals(grant.ClientId, request.ClientId, StringComparison.Ordinal))
            return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);

        if (budget is not null && !budget.TryTake("refresh:grant:" + grant.Id, connector.RefreshesPerGrantPerMinute, TimeSpan.FromMinutes(1)))
            return OidcTokenOutcome.Fail("slow_down", "Too many refreshes for this connection; wait a minute.", 429);

        // Spend first. Losing the CAS on a token that was already used is a replay: the whole family dies.
        if (!await grants.TryConsumeRefreshAsync(tokenId, now, ct))
        {
            if (await grants.GetRefreshAsync(tokenId, ct) is { ConsumedAt: not null } && await grants.RevokeGrantAsync(grant.Id, "reuse", now, ct))
                logger.LogWarning("MCP refresh token reuse: grant {GrantId} of client {ClientHost} revoked.", grant.Id, grant.ClientHost);
            return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);
        }
        if (grant.RevokedAt is not null || grant.ExpiresAt <= now) return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);

        var user = await LoadMemberAsync(grant.UserId, ct);
        if (user is null) return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);
        if (AuthWatermark.IsTokenStale(grant.CreatedAt.UtcDateTime, user.AuthNotBefore))
        {
            await grants.RevokeGrantAsync(grant.Id, "watermark", now, ct);
            return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);
        }

        var granted = Effective(grant, user);
        var scopes = granted;
        if (request.Scope is { Length: > 0 } narrowed)
        {
            scopes = Scopes(narrowed);
            if (!scopes.IsSubsetOf(granted)) return OidcTokenOutcome.Fail("invalid_scope", "A refresh can only narrow the granted scopes.");
        }
        await grants.TouchGrantAsync(grant.Id, now, ct);
        return await IssueAsync(grant, user.Id, scopes, now, ct);
    }

    /// <inheritdoc/>
    public async Task<McpAccess?> ValidateAccessAsync(string token, CancellationToken ct)
    {
        var connector = options.Value;
        if (!connector.Enabled || token.Length > 8192) return null;
        var result = await Handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = oidc.Value.IssuerBase,
            ValidAudience = connector.Resource,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidTypes = [AccessTokenType],
            IssuerSigningKeys = await keys.GetValidationKeysAsync(IOidcSigningKeyService.PurposeOidc, ct),
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
        });
        // Token kind and audience are both pinned: an oidc_access token (audience userinfo) or a login JWT (HS256) never passes.
        if (!result.IsValid || Claim(result, AzoaClaims.TokenUse) != McpClaims.TokenUseMcpAccess) return null;
        if (Claim(result, "sub") is not { } sub
            || Claim(result, McpClaims.GrantId) is not { } grantId || Claim(result, McpClaims.ClientId) is not { } clientId
            || !long.TryParse(Claim(result, "exp"), out var exp)) return null;

        // sub is the per-client pairwise subject; the member is resolved server-side from the grant and the reverse map only.
        var now = clock.GetUtcNow();
        if (await grants.GetGrantAsync(grantId, ct) is not { RevokedAt: null } grant || grant.ExpiresAt <= now
            || grant.ClientId != clientId || !connector.IsResource(grant.Resource)
            || await pairwise.ResolveAsync(clientId, sub, ct) != grant.UserId || !Guid.TryParseExact(grant.UserId, "N", out var userId)) return null;
        var user = await LoadMemberAsync(grant.UserId, ct);
        if (user is null || AuthWatermark.IsTokenStale(grant.CreatedAt.UtcDateTime, user.AuthNotBefore)) return null;

        var scopes = Scopes(Claim(result, "scope") ?? string.Empty);
        if (!scopes.IsSubsetOf(Scopes(grant.Scope))) return null;
        scopes.IntersectWith(Effective(grant, user));

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new("sub", userId.ToString()),
            new(AzoaClaims.TokenUse, McpClaims.TokenUseMcpAccess),
            new(AzoaClaims.AuthTime, grant.CreatedAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("iat", Claim(result, "iat") ?? grant.CreatedAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("exp", exp.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(McpClaims.GrantId, grant.Id),
            new(McpClaims.ClientId, grant.ClientId),
            new(McpClaims.PairwiseSubject, sub),
        };
        claims.AddRange(scopes.Order(StringComparer.Ordinal).Select(scope => new Claim("scope", scope)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, McpAccessAuthentication.SchemeName));
        return new McpAccess(userId, grant, scopes, principal, DateTimeOffset.FromUnixTimeSeconds(exp));
    }

    private async Task<OidcTokenOutcome> IssueAsync(McpGrant grant, Guid userId, IReadOnlySet<string> scopes, DateTimeOffset now, CancellationToken ct)
    {
        var connector = options.Value;
        var lifetime = connector.AccessTokenLifetime;
        var credentials = await keys.GetActiveSigningCredentialsAsync(IOidcSigningKeyService.PurposeOidc, ct);
        var scope = string.Join(' ', scopes.Order(StringComparer.Ordinal));
        var header = new JwtHeader(credentials) { ["typ"] = AccessTokenType };
        var payload = new JwtPayload
        {
            ["iss"] = oidc.Value.IssuerBase,
            // Never the internal account id: the client sees the OIDC pairwise subject for (client, member).
            ["sub"] = await pairwise.GetOrCreateAsync(grant.ClientId, grant.UserId, ct),
            ["aud"] = connector.Resource,
            [McpClaims.ClientId] = grant.ClientId,
            ["scope"] = scope,
            ["jti"] = Guid.NewGuid().ToString("N"),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = (now + lifetime).ToUnixTimeSeconds(),
            [AzoaClaims.TokenUse] = McpClaims.TokenUseMcpAccess,
            [McpClaims.GrantId] = grant.Id,
        };
        var response = new OidcTokenResponse
        {
            AccessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(header, payload)),
            IdToken = null,
            ExpiresIn = (int)lifetime.TotalSeconds,
            Scope = scope,
        };

        if (Scopes(grant.Scope).Contains(McpClaims.ScopeOfflineAccess))
        {
            var refresh = OidcIds.RandomToken();
            var idle = now + connector.RefreshIdleLifetime;
            await grants.CreateRefreshAsync(new McpRefreshToken
            {
                Id = OidcIds.CodeId(refresh),
                GrantId = grant.Id,
                CreatedAt = now,
                ExpiresAt = idle < grant.ExpiresAt ? idle : grant.ExpiresAt,
            }, ct);
            response.RefreshToken = refresh;
        }
        return new OidcTokenOutcome(response, null, null, 200);
    }

    private async Task<AZOA.WebAPI.Interfaces.IUser?> LoadMemberAsync(string userIdN, CancellationToken ct)
    {
        if (!Guid.TryParseExact(userIdN, "N", out var id) || id == AZOA.WebAPI.Services.Admin.NodeOperatorIdentity.UserId) return null;
        var user = (await users.GetByIdAsync(id, ct)).Result;
        return user is { IsActive: true, OwnerTenantId: null } ? user : null;
    }

    private static HashSet<string> Scopes(string value)
        => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    private static string? Claim(TokenValidationResult result, string name)
        => result.Claims.TryGetValue(name, out var value) ? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) : null;
}
