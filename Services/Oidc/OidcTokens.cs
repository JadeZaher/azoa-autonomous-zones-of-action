using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.McpConnector;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>Per-client pairwise subjects and their reverse map.</summary>
public interface IPairwiseSubjectService
{
    /// <summary>The stable pairwise <c>sub</c> of the user for the client; persists the reverse mapping.</summary>
    Task<string> GetOrCreateAsync(string clientId, string userIdN, CancellationToken ct);

    /// <summary>The user id (Guid N) behind a pairwise sub, or null when the pair is unknown.</summary>
    Task<string?> ResolveAsync(string clientId, string sub, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class PairwiseSubjectService(IOidcStore store, IOptions<OidcOptions> options) : IPairwiseSubjectService
{
    private const long CurrentVersion = 1;

    /// <inheritdoc/>
    public async Task<string> GetOrCreateAsync(string clientId, string userIdN, CancellationToken ct)
    {
        var row = await store.GetOrCreatePairwiseAsync(new OidcPairwiseSubject
        {
            Id = OidcIds.Hash("pairwise", clientId, userIdN),
            ClientId = clientId,
            UserId = userIdN,
            Sub = Compute(clientId, userIdN),
            Version = CurrentVersion,
        }, ct);
        return row.Sub;
    }

    /// <inheritdoc/>
    public async Task<string?> ResolveAsync(string clientId, string sub, CancellationToken ct)
        => (await store.GetPairwiseBySubAsync(clientId, sub, ct))?.UserId;

    // sub = base64url(HMAC-SHA256(HKDF(secret), "azoa-pairwise-v1|client|user")).
    private string Compute(string clientId, string userIdN)
    {
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(options.Value.PairwiseSecret), 32,
            salt: null, info: Encoding.UTF8.GetBytes("azoa-pairwise-v1"));
        return OidcIds.Base64Url(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"azoa-pairwise-v1|{clientId}|{userIdN}")));
    }
}

/// <summary>Inputs to <see cref="OidcClaimsBuilder"/>: everything the claim rules depend on, already resolved.</summary>
public sealed record OidcClaimsInput(
    bool ClientFirstParty, IReadOnlySet<string> Scopes, string Sub, string UserIdN,
    bool IsShell, string Email, bool EmailProven, bool ShareAzoaIdConsented);

/// <summary>The §2.4/§2.5 claim rules in one pure class.</summary>
public static class OidcClaimsBuilder
{
    /// <summary>Digest of the normalised address; an email change makes any stored proof stop matching.</summary>
    public static string EmailDigest(string email) => OidcIds.Hash("email", email.Trim().ToLowerInvariant());

    /// <summary>Identity claims for ID token and userinfo (no nonce, no protocol claims).</summary>
    public static Dictionary<string, object> Build(OidcClaimsInput input)
    {
        var claims = new Dictionary<string, object> { ["sub"] = input.Sub };

        // email and email_verified travel together or not at all; User.IsVerified is deliberately not trusted.
        if (input.Scopes.Contains(OidcClaims.ScopeEmail) && !input.IsShell && input.EmailProven && input.Email.Length > 0)
        {
            claims["email"] = input.Email;
            claims["email_verified"] = true;
        }

        // azoa_id is silently absent (never an error) unless first-party or per-site consent.
        if (input.Scopes.Contains(OidcClaims.ScopeAzoa) && !input.IsShell && (input.ClientFirstParty || input.ShareAzoaIdConsented))
            claims[OidcClaims.AzoaId] = input.UserIdN;
        return claims;
    }
}

/// <summary>Result of a token-endpoint call.</summary>
public sealed record OidcTokenOutcome(OidcTokenResponse? Response, string? Error, string? Description, int Status)
{
    public static OidcTokenOutcome Fail(string error, string? description = null, int status = 400) => new(null, error, description, status);
}

/// <summary>Parsed token-endpoint request (form fields plus optional Basic credentials).</summary>
public sealed record OidcTokenRequest(string? GrantType, string? Code, string? RedirectUri, string? CodeVerifier, string? ClientId, string? ClientSecret,
    string? RefreshToken = null, string? Resource = null, string? Scope = null);

/// <summary>Authorization-code exchange.</summary>
public interface IOidcTokenService
{
    Task<OidcTokenOutcome> ExchangeAsync(OidcTokenRequest request, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcTokenService(
    IOidcStore store, IUserStore users, IOidcSigningKeyService keys, IPairwiseSubjectService pairwise,
    IOptions<OidcOptions> options, TimeProvider clock, IMcpTokenService? connector = null) : IOidcTokenService
{
    /// <inheritdoc/>
    public async Task<OidcTokenOutcome> ExchangeAsync(OidcTokenRequest request, CancellationToken ct)
    {
        // Refresh tokens exist only for connector grants (Services/McpConnector/AGENTS.md §tokens).
        if (request.GrantType == "refresh_token" && connector is not null)
            return await connector.RefreshAsync(request, ct);
        if (request.GrantType != "authorization_code")
            return OidcTokenOutcome.Fail(OidcErrors.UnsupportedGrantType);
        if (string.IsNullOrEmpty(request.ClientId))
            return OidcTokenOutcome.Fail(OidcErrors.InvalidClient, status: 401);
        // A metadata-document client is public: no registry row, no secret; the code binds it to its own client_id.
        var documentClient = connector is not null && McpClientRules.IsMetadataDocumentUrl(request.ClientId, out _);
        var client = documentClient ? null : await store.GetClientAsync(request.ClientId, ct);
        if (documentClient ? !string.IsNullOrEmpty(request.ClientSecret) : client is not { Status: "active" } || !AuthenticateClient(client, request.ClientSecret))
            return OidcTokenOutcome.Fail(OidcErrors.InvalidClient, status: 401);
        if (string.IsNullOrEmpty(request.Code))
            return OidcTokenOutcome.Fail(OidcErrors.InvalidRequest, "code is required.");

        var now = clock.GetUtcNow();
        var codeId = OidcIds.CodeId(request.Code);
        var code = await store.GetCodeAsync(codeId, ct);
        if (code is null) return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);

        // Spend first: a wrong verifier or redirect burns the code too (single-use CAS). A lost race is a replay.
        if (!await store.TryConsumeCodeAsync(codeId, now, ct))
        {
            // The row read above predates the CAS; only a fresh read says whether the code was really spent (vs merely expired).
            if (await store.GetCodeAsync(codeId, ct) is { ConsumedAt: not null } replayed)
            {
                await store.RevokeCodeAsync(codeId, now, ct);
                // The first exchange may already hold a connector grant: a replayed code ends it (Services/McpConnector/AGENTS.md §refresh).
                if (connector is not null && replayed.Resource is not null) await connector.RevokeForCodeAsync(codeId, ct);
            }
            return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);
        }

        if (code.ClientId != request.ClientId
            || !string.Equals(code.RedirectUri, request.RedirectUri, StringComparison.Ordinal)
            || !VerifierMatches(code.CodeChallenge, request.CodeVerifier))
            return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);

        var user = Guid.TryParseExact(code.UserId, "N", out var userGuid) ? (await users.GetByIdAsync(userGuid, ct)).Result : null;
        if (user is null || !user.IsActive || user.OwnerTenantId is not null)
            return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);
        // RFC 8707: a code issued for the MCP resource yields only an mcp_access token; a relying-party code never does.
        if (code.Resource is not null)
            return connector is null ? OidcTokenOutcome.Fail("invalid_target") : await connector.IssueFromCodeAsync(code, user, request, ct);
        if (request.Resource is not null || client is null)
            return OidcTokenOutcome.Fail("invalid_target", "This code was not issued for a resource.");
        if (client.TenantId is not null
            && await store.GetMembershipAsync(client.TenantId, code.UserId, ct) is not { Status: "active" })
            return OidcTokenOutcome.Fail(OidcErrors.InvalidGrant);

        var sub = await pairwise.GetOrCreateAsync(client.Id, code.UserId, ct);
        var scopes = code.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var proof = await store.GetEmailProofAsync(code.UserId, ct);
        var identity = OidcClaimsBuilder.Build(new OidcClaimsInput(
            client.FirstParty, scopes, sub, code.UserId, IsShell: false, user.Email,
            EmailProven: IsEmailProven(proof, user.Email), code.ShareAzoaId));

        var jti = Guid.NewGuid().ToString("N");
        var credentials = await keys.GetActiveSigningCredentialsAsync(IOidcSigningKeyService.PurposeOidc, ct);
        var accessLifetime = options.Value.AccessTokenLifetime;
        var accessToken = Mint(credentials, OidcClaims.AccessTokenType, new Dictionary<string, object>
        {
            ["iss"] = options.Value.IssuerBase,
            ["sub"] = sub,
            ["aud"] = options.Value.UserInfoEndpoint,
            ["client_id"] = client.Id,
            ["scope"] = code.Scope,
            ["jti"] = jti,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = (now + accessLifetime).ToUnixTimeSeconds(),
            [OidcClaims.TokenUse] = OidcClaims.TokenUseAccess,
        });

        var idClaims = new Dictionary<string, object>(identity)
        {
            ["iss"] = options.Value.IssuerBase,
            ["aud"] = client.Id,
            ["azp"] = client.Id,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = (now + options.Value.IdTokenLifetime).ToUnixTimeSeconds(),
            ["nonce"] = code.Nonce,
            ["auth_time"] = code.AuthTime,
            ["at_hash"] = OidcIds.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken))[..16]),
            [OidcClaims.TokenUse] = OidcClaims.TokenUseId,
        };
        var idToken = Mint(credentials, OidcClaims.IdTokenType, idClaims);

        await store.SetAccessJtiAsync(codeId, jti, ct);
        return new OidcTokenOutcome(new OidcTokenResponse
        {
            AccessToken = accessToken,
            IdToken = idToken,
            ExpiresIn = (int)accessLifetime.TotalSeconds,
        }, null, null, 200);
    }

    /// <summary>True when a mailbox proof exists for the user's current address.</summary>
    internal static bool IsEmailProven(OidcEmailProof? proof, string email)
        => proof is { Method: "azoa-mailbox", EmailDigest: { } digest } && digest == OidcClaimsBuilder.EmailDigest(email);

    private static bool AuthenticateClient(OidcClient client, string? secret)
        => client.TokenEndpointAuthMethod == "none"
            ? string.IsNullOrEmpty(secret)
            : OpaqueTokenDigest.Matches(client.SecretDigest, secret);

    // RFC 7636 S256: BASE64URL(SHA256(verifier)) == challenge, compared in constant time.
    private static bool VerifierMatches(string challenge, string? verifier)
    {
        if (verifier is not { Length: >= 43 and <= 128 }) return false;
        var computed = OidcIds.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    private static string Mint(SigningCredentials credentials, string type, Dictionary<string, object> claims)
    {
        var header = new JwtHeader(credentials) { ["typ"] = type };
        var payload = new JwtPayload();
        foreach (var (name, value) in claims) payload[name] = value;
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(header, payload));
    }
}

/// <summary>Validates OIDC tokens against the OIDC keys only; a login JWT can never pass.</summary>
public sealed class OidcTokenValidator(IOidcSigningKeyService keys, IOptions<OidcOptions> options)
{
    private static readonly JsonWebTokenHandler Handler = new() { MapInboundClaims = false };

    /// <summary>Access token: ES256, <c>typ=at+jwt</c>, audience = userinfo endpoint, lifetime enforced.</summary>
    public async Task<TokenValidationResult> ValidateAccessTokenAsync(string token, CancellationToken ct)
        => await Handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = options.Value.IssuerBase,
            ValidAudience = options.Value.UserInfoEndpoint,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidTypes = [OidcClaims.AccessTokenType],
            IssuerSigningKeys = await keys.GetValidationKeysAsync(IOidcSigningKeyService.PurposeOidc, ct),
            RequireSignedTokens = true,
            ClockSkew = TimeSpan.FromSeconds(30),
        });

    /// <summary>ID token hint: signature, issuer and type checked; expiry and audience are the caller's concern (RP-initiated logout).</summary>
    public async Task<TokenValidationResult> ValidateIdTokenHintAsync(string token, CancellationToken ct)
        => await Handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = options.Value.IssuerBase,
            ValidateAudience = false,
            ValidateLifetime = false,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidTypes = [OidcClaims.IdTokenType],
            IssuerSigningKeys = await keys.GetValidationKeysAsync(IOidcSigningKeyService.PurposeOidc, ct),
            RequireSignedTokens = true,
        });
}

/// <summary>Result of a userinfo call; any refusal is the same <c>invalid_token</c>.</summary>
public sealed record OidcUserInfoOutcome(IReadOnlyDictionary<string, object>? Claims)
{
    public bool IsValid => Claims is not null;
}

/// <summary>Userinfo endpoint logic.</summary>
public interface IOidcUserInfoService
{
    Task<OidcUserInfoOutcome> GetAsync(string accessToken, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcUserInfoService(
    OidcTokenValidator validator, IOidcStore store, IUserStore users, IPairwiseSubjectService pairwise) : IOidcUserInfoService
{
    private static readonly OidcUserInfoOutcome Refused = new((IReadOnlyDictionary<string, object>?)null);

    /// <inheritdoc/>
    public async Task<OidcUserInfoOutcome> GetAsync(string accessToken, CancellationToken ct)
    {
        var result = await validator.ValidateAccessTokenAsync(accessToken, ct);
        if (!result.IsValid || result.Claim(OidcClaims.TokenUse) != OidcClaims.TokenUseAccess) return Refused;

        var clientId = result.Claim("client_id");
        var sub = result.Claim("sub");
        var jti = result.Claim("jti");
        if (clientId is null || sub is null || jti is null) return Refused;
        if (await store.GetClientAsync(clientId, ct) is not { Status: "active" } client) return Refused;
        if (await store.IsAccessJtiRevokedAsync(jti, ct)) return Refused;

        var userIdN = await pairwise.ResolveAsync(clientId, sub, ct);
        if (userIdN is null || !Guid.TryParseExact(userIdN, "N", out var userGuid)) return Refused;
        var user = (await users.GetByIdAsync(userGuid, ct)).Result;
        if (user is null || !user.IsActive || user.OwnerTenantId is not null) return Refused;

        if (client.TenantId is not null && await store.GetMembershipAsync(client.TenantId, userIdN, ct) is not { Status: "active" })
            return Refused;
        if (await store.GetConsentAsync(userIdN, clientId, ct) is not { RevokedAt: null } consent) return Refused;

        var scopes = (result.Claim("scope") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var proof = await store.GetEmailProofAsync(userIdN, ct);
        var claims = OidcClaimsBuilder.Build(new OidcClaimsInput(
            client.FirstParty, scopes, sub, userIdN, IsShell: false, user.Email,
            OidcTokenService.IsEmailProven(proof, user.Email), consent.ShareAzoaId));
        return new OidcUserInfoOutcome(claims);
    }
}

internal static class TokenValidationResultExtensions
{
    /// <summary>String value of a validated claim, or null.</summary>
    public static string? Claim(this TokenValidationResult result, string name)
        => result.Claims.TryGetValue(name, out var value) ? value?.ToString() : null;
}
