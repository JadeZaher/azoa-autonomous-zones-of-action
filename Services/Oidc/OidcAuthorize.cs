using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.McpConnector;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>Outcome of <c>complete</c>/<c>deny</c>: a redirect URL or a typed refusal.</summary>
public sealed record OidcCompleteOutcome(string? RedirectUri, string? Error, int Status)
{
    public static OidcCompleteOutcome Fail(string error, int status) => new(null, error, status);
}

/// <summary>The authenticated AZOA session driving <c>complete</c>; claims-derived, never body-derived.</summary>
public sealed record OidcSessionCaller(Guid UserId, long? AuthTime);

/// <summary>Authorization endpoint logic (design §2.2).</summary>
public interface IOidcAuthorizeService
{
    /// <summary>Validates the query and returns the URL to 302 to (frontend, or an error redirect to the client).</summary>
    Task<string> BeginAsync(IReadOnlyDictionary<string, string[]> query, CancellationToken ct);

    Task<PublicAuthorizeRequest?> GetPublicAsync(string requestId, CancellationToken ct);

    Task<AuthorizeContextResponse?> GetContextAsync(string requestId, Guid userId, CancellationToken ct);

    Task<OidcCompleteOutcome> CompleteAsync(string requestId, OidcSessionCaller caller, CompleteAuthorizeRequest body, CancellationToken ct);

    /// <summary>User declined: spends the request and returns the <c>access_denied</c> redirect.</summary>
    Task<OidcCompleteOutcome> DenyAsync(string requestId, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcAuthorizeService(
    IOidcStore store, IUserStore users, IOptions<OidcOptions> options, IHostEnvironment environment, TimeProvider clock,
    IMcpAuthorizeService? connector = null) : IOidcAuthorizeService
{
    private static readonly HashSet<string> PromptValues = new(StringComparer.Ordinal) { "login", "create", "consent" };

    /// <inheritdoc/>
    public async Task<string> BeginAsync(IReadOnlyDictionary<string, string[]> query, CancellationToken ct)
    {
        if (query.Any(pair => pair.Value.Length > 1)) return FrontendError(OidcErrors.InvalidRequest);
        // RFC 8707 resource or a metadata-document client_id: the MCP connector branch (Services/McpConnector/AGENTS.md §authorize).
        if (connector?.Handles(query) == true) return await connector.BeginAsync(query, ct);

        var clientId = Single(query, "client_id");
        if (clientId is null || await store.GetClientAsync(clientId, ct) is not { Status: "active" } client)
            return FrontendError(OidcErrors.UnknownClient);

        // Exact, ordinal match only: no prefix, no wildcard. A bad redirect is never redirected to.
        var redirectUri = Single(query, "redirect_uri");
        if (redirectUri is null || !client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal) || !IsAcceptableRedirect(redirectUri))
            return FrontendError(OidcErrors.BadRedirectUri);

        var state = Single(query, "state");
        string Fail(string error) => ClientRedirect(redirectUri, state, ("error", error));

        if (Single(query, "response_type") != "code") return Fail(OidcErrors.UnsupportedResponseType);

        var challenge = Single(query, "code_challenge");
        if (challenge is not { Length: 43 } || challenge.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            return Fail(OidcErrors.InvalidRequest);
        if (Single(query, "code_challenge_method") != "S256") return Fail(OidcErrors.InvalidRequest);

        var scopes = (Single(query, "scope") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
        if (!scopes.Contains(OidcClaims.ScopeOpenId)) return Fail(OidcErrors.InvalidRequest);
        scopes = scopes.Where(OidcClaims.SupportedScopes.Contains).ToList();

        var nonce = Single(query, "nonce");
        if (string.IsNullOrEmpty(nonce)) return Fail(OidcErrors.InvalidRequest);

        var prompt = (Single(query, "prompt") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
        if (prompt.Any(token => !PromptValues.Contains(token)) || (prompt.Contains("create") && prompt.Count > 1))
            return Fail(OidcErrors.InvalidRequest);

        var now = clock.GetUtcNow();
        var pending = new OidcPendingRequest
        {
            Id = OidcIds.RandomToken(24),
            Kind = "authorize",
            ClientId = client.Id,
            RedirectUri = redirectUri,
            State = state,
            Scope = string.Join(' ', scopes),
            Nonce = nonce,
            CodeChallenge = challenge,
            Prompt = prompt.Count == 0 ? null : string.Join(' ', prompt),
            CreatedAt = now,
            ExpiresAt = now + options.Value.PendingRequestLifetime,
        };
        await store.CreatePendingAsync(pending, ct);
        var page = prompt.Contains("create") ? "create" : "login";
        return QueryHelpers.AddQueryString($"{FrontendBase}/oidc/{page}", "request", pending.Id);
    }

    /// <inheritdoc/>
    public async Task<PublicAuthorizeRequest?> GetPublicAsync(string requestId, CancellationToken ct)
    {
        if (await LoadLivePendingAsync(requestId, ct) is not { } pending) return null;
        if (pending.Resource is not null) return connector?.Describe(pending);
        if (await store.GetClientAsync(pending.ClientId, ct) is not { Status: "active" } client) return null;
        return new PublicAuthorizeRequest(client.DisplayName, client.VerifiedDomain, client.FirstParty, PromptTokens(pending),
            CanCreateAccount: client.AllowSignup && PromptTokens(pending).Contains("create"));
    }

    /// <inheritdoc/>
    public async Task<AuthorizeContextResponse?> GetContextAsync(string requestId, Guid userId, CancellationToken ct)
    {
        if (await LoadLivePendingAsync(requestId, ct) is not { } pending) return null;
        if (pending.Resource is not null) return connector is null ? null : await connector.GetContextAsync(pending, userId, ct);
        if (await store.GetClientAsync(pending.ClientId, ct) is not { Status: "active" } client) return null;

        var userIdN = userId.ToString("N");
        var membership = client.TenantId is null ? null : await store.GetMembershipAsync(client.TenantId, userIdN, ct);
        var consent = await store.GetConsentAsync(userIdN, client.Id, ct);
        var scopes = Scopes(pending);
        var user = (await users.GetByIdAsync(userId, ct)).Result;
        var proof = await store.GetEmailProofAsync(userIdN, ct);
        var tenantName = client.TenantId is null ? client.DisplayName : (await store.GetProfileAsync(client.TenantId, ct))?.DisplayName ?? client.DisplayName;

        return new AuthorizeContextResponse(
            MembershipExists: membership is { Status: "active" },
            ConsentRequired: ConsentRequired(pending, client, membership, consent),
            AzoaScopeOffered: scopes.Contains(OidcClaims.ScopeAzoa) && !client.FirstParty,
            EmailOffered: scopes.Contains(OidcClaims.ScopeEmail),
            EmailProven: user is not null && OidcTokenService.IsEmailProven(proof, user.Email),
            TenantName: tenantName);
    }

    /// <inheritdoc/>
    public async Task<OidcCompleteOutcome> CompleteAsync(string requestId, OidcSessionCaller caller, CompleteAuthorizeRequest body, CancellationToken ct)
    {
        if (await LoadLivePendingAsync(requestId, ct) is not { } pending)
            return OidcCompleteOutcome.Fail(OidcErrors.RequestExpired, 404);
        if (pending.Resource is not null)
            return connector is null ? OidcCompleteOutcome.Fail(OidcErrors.RequestExpired, 404) : await connector.CompleteAsync(pending, caller, body, ct);
        if (await store.GetClientAsync(pending.ClientId, ct) is not { Status: "active" } client)
            return OidcCompleteOutcome.Fail(OidcErrors.UnknownClient, 404);

        // A shell account (owned by a tenant) or an inactive user can never complete an OIDC authorize.
        var user = (await users.GetByIdAsync(caller.UserId, ct)).Result;
        if (user is null || !user.IsActive || user.OwnerTenantId is not null)
            return OidcCompleteOutcome.Fail(OidcErrors.AccessDenied, 403);

        var now = clock.GetUtcNow();
        var prompt = PromptTokens(pending);
        if (prompt.Contains("login") && (caller.AuthTime is not { } authTime || authTime < pending.CreatedAt.ToUnixTimeSeconds()))
            return OidcCompleteOutcome.Fail("reauthentication_required", 401);

        var userIdN = caller.UserId.ToString("N");
        var membership = client.TenantId is null ? null : await store.GetMembershipAsync(client.TenantId, userIdN, ct);
        var consent = await store.GetConsentAsync(userIdN, client.Id, ct);
        // The server decides whether consent is needed; the body can only supply it, never waive it.
        if (ConsentRequired(pending, client, membership, consent) && body.Consent != true)
            return OidcCompleteOutcome.Fail("consent_required", 409);

        var scopes = Scopes(pending);
        var offerShare = scopes.Contains(OidcClaims.ScopeAzoa) && !client.FirstParty;
        var share = offerShare && (body.ShareAzoaId ?? consent is { RevokedAt: null, ShareAzoaId: true });

        if (client.TenantId is not null)
        {
            await store.UpsertMembershipAsync(new TenantMembership
            {
                Id = OidcIds.Hash(client.TenantId, userIdN),
                TenantId = client.TenantId,
                UserId = userIdN,
                Status = "active",
                ShareAzoaId = share,
                Roles = membership?.Roles ?? [],
                JoinedAt = membership is { Status: "active" } ? membership.JoinedAt : now,
            }, ct);
        }

        await store.UpsertConsentAsync(new OidcClientConsent
        {
            Id = OidcIds.Hash(userIdN, client.Id),
            UserId = userIdN,
            ClientId = client.Id,
            ShareAzoaId = share,
            GrantedScopes = string.Join(' ', (consent is { RevokedAt: null } ? GrantedScopes(consent) : new HashSet<string>()).Union(scopes, StringComparer.Ordinal)),
            GrantedAt = consent is { RevokedAt: null } ? consent.GrantedAt : now,
        }, ct);

        var code = OidcIds.RandomToken();
        await store.CreateCodeAsync(new OidcAuthorizationCode
        {
            Id = OidcIds.CodeId(code),
            ClientId = client.Id,
            UserId = userIdN,
            RedirectUri = pending.RedirectUri!,
            CodeChallenge = pending.CodeChallenge!,
            Nonce = pending.Nonce ?? string.Empty,
            Scope = pending.Scope ?? string.Empty,
            AuthTime = caller.AuthTime ?? now.ToUnixTimeSeconds(),
            ShareAzoaId = client.FirstParty || share,
            CreatedAt = now,
            ExpiresAt = now + options.Value.CodeLifetime,
        }, ct);

        // Single use: only the caller that removes the parked request gets to hand the code out.
        if (!await store.TryDeletePendingAsync(pending.Id, ct))
            return OidcCompleteOutcome.Fail(OidcErrors.RequestExpired, 404);
        return new OidcCompleteOutcome(ClientRedirect(pending.RedirectUri!, pending.State, ("code", code)), null, 200);
    }

    /// <inheritdoc/>
    public async Task<OidcCompleteOutcome> DenyAsync(string requestId, CancellationToken ct)
    {
        if (await LoadLivePendingAsync(requestId, ct) is not { } pending || !await store.TryDeletePendingAsync(pending.Id, ct))
            return OidcCompleteOutcome.Fail(OidcErrors.RequestExpired, 404);
        return new OidcCompleteOutcome(ClientRedirect(pending.RedirectUri!, pending.State, ("error", OidcErrors.AccessDenied)), null, 200);
    }

    private string FrontendBase => options.Value.FrontendBaseUrl.TrimEnd('/');

    private string FrontendError(string code) => QueryHelpers.AddQueryString($"{FrontendBase}/oidc/error", "code", code);

    // RFC 9207: iss is echoed so a client can detect mix-up attacks.
    private string ClientRedirect(string redirectUri, string? state, (string Name, string Value) result)
    {
        var parameters = new Dictionary<string, string?> { [result.Name] = result.Value, ["iss"] = options.Value.IssuerBase };
        if (state is not null) parameters["state"] = state;
        return QueryHelpers.AddQueryString(redirectUri, parameters);
    }

    private async Task<OidcPendingRequest?> LoadLivePendingAsync(string requestId, CancellationToken ct)
    {
        var pending = await store.GetPendingAsync(requestId, ct);
        return pending is { Kind: "authorize" } && pending.ExpiresAt > clock.GetUtcNow() ? pending : null;
    }

    private bool IsAcceptableRedirect(string redirectUri)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) || uri.Fragment.Length > 0) return false;
        if (uri.Scheme == Uri.UriSchemeHttps) return true;
        return environment.IsDevelopment() && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
    }

    private static bool ConsentRequired(OidcPendingRequest pending, OidcClient client, TenantMembership? membership, OidcClientConsent? consent)
        => PromptTokens(pending).Contains("consent")
           || consent is not { RevokedAt: null }
           || !Scopes(pending).IsSubsetOf(GrantedScopes(consent))
           || (client.TenantId is not null && membership is not { Status: "active" });

    private static HashSet<string> GrantedScopes(OidcClientConsent consent)
        => consent.GrantedScopes.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    private static string[] PromptTokens(OidcPendingRequest pending)
        => (pending.Prompt ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static HashSet<string> Scopes(OidcPendingRequest pending)
        => (pending.Scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    private static string? Single(IReadOnlyDictionary<string, string[]> query, string name)
        => query.TryGetValue(name, out var values) && values.Length == 1 && values[0].Length > 0 ? values[0] : null;
}

/// <summary>RP-initiated logout (design §2.6).</summary>
public interface IOidcEndSessionService
{
    /// <summary>Parks the request and returns the frontend logout URL.</summary>
    Task<string> BeginAsync(IReadOnlyDictionary<string, string[]> query, CancellationToken ct);

    /// <summary>Single-use completion; the final client redirect, or null when there is none to follow.</summary>
    Task<string?> CompleteAsync(string requestId, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class OidcEndSessionService(
    IOidcStore store, OidcTokenValidator validator, IOptions<OidcOptions> options, TimeProvider clock) : IOidcEndSessionService
{
    /// <inheritdoc/>
    public async Task<string> BeginAsync(IReadOnlyDictionary<string, string[]> query, CancellationToken ct)
    {
        string? First(string name) => query.TryGetValue(name, out var values) && values.Length == 1 && values[0].Length > 0 ? values[0] : null;

        string? clientId = null;
        string? redirect = null;
        if (First("id_token_hint") is { } hint)
        {
            // Signature, issuer and type are verified; expiry is ignored per RP-initiated logout.
            var result = await validator.ValidateIdTokenHintAsync(hint, ct);
            if (result.IsValid && result.Claim(OidcClaims.TokenUse) == OidcClaims.TokenUseId)
                clientId = result.Claim("aud");
        }

        if (clientId is not null && await store.GetClientAsync(clientId, ct) is { } client
            && First("post_logout_redirect_uri") is { } requested
            && client.PostLogoutRedirectUris.Contains(requested, StringComparer.Ordinal))
            redirect = requested;

        var now = clock.GetUtcNow();
        var pending = new OidcPendingRequest
        {
            Id = OidcIds.RandomToken(24),
            Kind = "end_session",
            ClientId = clientId ?? "-",
            RedirectUri = redirect,
            State = redirect is null ? null : First("state"),
            CreatedAt = now,
            ExpiresAt = now + options.Value.PendingRequestLifetime,
        };
        await store.CreatePendingAsync(pending, ct);
        return QueryHelpers.AddQueryString($"{options.Value.FrontendBaseUrl.TrimEnd('/')}/oidc/logout", "request", pending.Id);
    }

    /// <inheritdoc/>
    public async Task<string?> CompleteAsync(string requestId, CancellationToken ct)
    {
        var pending = await store.GetPendingAsync(requestId, ct);
        if (pending is not { Kind: "end_session" } || pending.ExpiresAt <= clock.GetUtcNow()
            || !await store.TryDeletePendingAsync(requestId, ct))
            return null;
        if (pending.RedirectUri is null) return null;
        return pending.State is null ? pending.RedirectUri : QueryHelpers.AddQueryString(pending.RedirectUri, "state", pending.State);
    }
}
