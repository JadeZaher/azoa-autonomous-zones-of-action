using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.DeveloperAccess;
using AZOA.WebAPI.Services.Oidc;
using AZOA.WebAPI.Services.OperatorAttestation;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>Resolves a connector client: a metadata-document URL, or an operator-registered OIDC client.</summary>
public interface IMcpClientDirectory
{
    /// <summary>The client and its redirect URIs, or null when it is unknown, retired or its document is refused.</summary>
    Task<McpClientDescriptor?> ResolveAsync(string clientId, CancellationToken ct);

    /// <summary>Name and host for display; never fails (falls back to the URL's host).</summary>
    Task<(string Name, string Host)> DescribeAsync(string clientId, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class McpClientDirectory(IOidcStore store, IMcpClientMetadataFetcher fetcher) : IMcpClientDirectory
{
    /// <inheritdoc/>
    public async Task<McpClientDescriptor?> ResolveAsync(string clientId, CancellationToken ct)
    {
        if (McpClientRules.IsMetadataDocumentUrl(clientId, out _)) return (await fetcher.FetchAsync(clientId, ct)).Client;
        // A registered relying party is a connector client only when the operator flagged it so.
        return await store.GetClientAsync(clientId, ct) is { Status: "active", McpConnector: true } client
            ? new McpClientDescriptor(client.Id, client.DisplayName, client.VerifiedDomain, client.RedirectUris)
            : null;
    }

    /// <inheritdoc/>
    public async Task<(string Name, string Host)> DescribeAsync(string clientId, CancellationToken ct)
    {
        var resolved = await ResolveAsync(clientId, ct);
        if (resolved is not null) return (McpClientRules.CleanName(resolved.ClientName), resolved.Host);
        var host = McpClientRules.IsMetadataDocumentUrl(clientId, out var uri) ? uri.IdnHost : clientId;
        return (host, host);
    }
}

/// <summary>Connector branch of the authorization endpoint; see Services/McpConnector/AGENTS.md §authorize.</summary>
public interface IMcpAuthorizeService
{
    /// <summary>True when the connector is on and the request names a resource or a metadata-document client.</summary>
    bool Handles(IReadOnlyDictionary<string, string[]> query);

    Task<string> BeginAsync(IReadOnlyDictionary<string, string[]> query, CancellationToken ct);

    PublicAuthorizeRequest Describe(OidcPendingRequest pending);

    Task<AuthorizeContextResponse> GetContextAsync(OidcPendingRequest pending, Guid userId, CancellationToken ct);

    Task<OidcCompleteOutcome> CompleteAsync(OidcPendingRequest pending, OidcSessionCaller caller, CompleteAuthorizeRequest body, CancellationToken ct);
}

/// <inheritdoc/>
public sealed class McpAuthorizeService(
    IOidcStore store, IMcpClientDirectory clients, IUserStore users, DeveloperAccessService developerAccess, IConfiguration configuration,
    IOptions<McpConnectorOptions> options, IOptions<OidcOptions> oidc, TimeProvider clock) : IMcpAuthorizeService
{
    public const string ResourceName = "AZOA MCP";
    private static readonly HashSet<string> PromptValues = new(StringComparer.Ordinal) { "login", "consent" };

    /// <summary>Plain sentences for each scope; the consent page shows exactly these.</summary>
    public static readonly IReadOnlyDictionary<string, string> ScopeSentences = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [McpClaims.ScopeRead] = "Read your AZOA profile and workflows, and the runs it starts.",
        [McpClaims.ScopeDevelop] = "Create and publish workflows as you (needs developer access).",
        [McpClaims.ScopeExecute] = "Run workflows for you on this test node. Anything that changes your wallets, votes, loans or data, or that signs a payment, waits for you to approve it in AZOA.",
        [McpClaims.ScopeOfflineAccess] = "Stay connected for up to 30 days without signing in again.",
    };

    /// <inheritdoc/>
    public bool Handles(IReadOnlyDictionary<string, string[]> query)
        => options.Value.Enabled && (query.ContainsKey("resource") || McpClientRules.IsMetadataDocumentUrl(Single(query, "client_id"), out _));

    /// <inheritdoc/>
    public async Task<string> BeginAsync(IReadOnlyDictionary<string, string[]> query, CancellationToken ct)
    {
        var clientId = Single(query, "client_id");
        if (clientId is null || await clients.ResolveAsync(clientId, ct) is not { } client) return FrontendError(OidcErrors.UnknownClient);

        // Never redirect to an address the client did not declare: exact https, or loopback http with any port.
        var redirectUri = Single(query, "redirect_uri");
        if (redirectUri is null || !McpClientRules.RedirectMatches(client.RedirectUris, redirectUri)) return FrontendError(OidcErrors.BadRedirectUri);

        var state = Single(query, "state");
        string Fail(string error) => ClientRedirect(redirectUri, state, ("error", error));

        if (Single(query, "response_type") != "code") return Fail(OidcErrors.UnsupportedResponseType);
        var challenge = Single(query, "code_challenge");
        if (challenge is not { Length: 43 } || challenge.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            || Single(query, "code_challenge_method") != "S256") return Fail(OidcErrors.InvalidRequest);
        // RFC 8707: an MCP token exists only for this node's MCP URL.
        if (!options.Value.IsResource(Single(query, "resource"))) return Fail("invalid_target");

        var prompt = (Single(query, "prompt") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
        if (prompt.Any(token => !PromptValues.Contains(token))) return Fail(OidcErrors.InvalidRequest);

        var requested = (Single(query, "scope") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(McpClaims.SupportedScopes.Contains).Append(McpClaims.ScopeRead).ToHashSet(StringComparer.Ordinal);

        var now = clock.GetUtcNow();
        var pending = new OidcPendingRequest
        {
            Id = OidcIds.RandomToken(24),
            Kind = "authorize",
            ClientId = client.ClientId,
            RedirectUri = redirectUri,
            State = state,
            Scope = string.Join(' ', McpClaims.SupportedScopes.Where(requested.Contains)),
            CodeChallenge = challenge,
            Prompt = prompt.Count == 0 ? null : string.Join(' ', prompt),
            Resource = options.Value.Resource,
            ClientName = client.ClientName,
            ClientHost = client.Host,
            CreatedAt = now,
            ExpiresAt = now + oidc.Value.PendingRequestLifetime,
        };
        await store.CreatePendingAsync(pending, ct);
        return QueryHelpers.AddQueryString($"{FrontendBase}/oidc/login", "request", pending.Id);
    }

    /// <inheritdoc/>
    public PublicAuthorizeRequest Describe(OidcPendingRequest pending)
        => new(McpClientRules.CleanName(pending.ClientName) is { Length: > 0 } name ? name : pending.ClientHost ?? "Unknown client", pending.ClientHost ?? string.Empty, FirstParty: false,
            Prompt(pending), CanCreateAccount: false, Connector: new ConnectorRequestView(pending.Resource!, ResourceName));

    /// <inheritdoc/>
    public async Task<AuthorizeContextResponse> GetContextAsync(OidcPendingRequest pending, Guid userId, CancellationToken ct)
        => new(MembershipExists: true, ConsentRequired: true, AzoaScopeOffered: false, EmailOffered: false, EmailProven: false,
            TenantName: McpClientRules.CleanName(pending.ClientName) is { Length: > 0 } name ? name : pending.ClientHost ?? string.Empty, ConnectorScopes: await OffersAsync(pending, userId, ct));

    /// <inheritdoc/>
    public async Task<OidcCompleteOutcome> CompleteAsync(OidcPendingRequest pending, OidcSessionCaller caller, CompleteAuthorizeRequest body, CancellationToken ct)
    {
        // Invite-only stays intact: only an existing, active, non-shell member gets a code; this flow creates no account.
        var user = (await users.GetByIdAsync(caller.UserId, ct)).Result;
        if (user is null || !user.IsActive || user.OwnerTenantId is not null || user.Id == AZOA.WebAPI.Services.Admin.NodeOperatorIdentity.UserId)
            return OidcCompleteOutcome.Fail(OidcErrors.AccessDenied, 403);
        if (Prompt(pending).Contains("login") && (caller.AuthTime is not { } authTime || authTime < pending.CreatedAt.ToUnixTimeSeconds()))
            return OidcCompleteOutcome.Fail("reauthentication_required", 401);
        // Consent is always shown for a connector; the body can give it, never skip it.
        if (body.Consent != true) return OidcCompleteOutcome.Fail("consent_required", 409);

        var offers = await OffersAsync(pending, caller.UserId, ct);
        var granted = offers.Where(offer => offer.Available && (!offer.Optional || body.GrantExecute == true)).Select(offer => offer.Scope).ToList();

        var now = clock.GetUtcNow();
        var userIdN = caller.UserId.ToString("N");
        // The connector grant (created at token exchange) is the consent record; relying-party consent rows are never touched (L3).
        var code = OidcIds.RandomToken();
        await store.CreateCodeAsync(new OidcAuthorizationCode
        {
            Id = OidcIds.CodeId(code),
            ClientId = pending.ClientId,
            UserId = userIdN,
            RedirectUri = pending.RedirectUri!,
            CodeChallenge = pending.CodeChallenge!,
            Scope = string.Join(' ', granted),
            AuthTime = caller.AuthTime ?? now.ToUnixTimeSeconds(),
            Resource = pending.Resource,
            CreatedAt = now,
            ExpiresAt = now + oidc.Value.CodeLifetime,
        }, ct);

        if (!await store.TryDeletePendingAsync(pending.Id, ct)) return OidcCompleteOutcome.Fail(OidcErrors.RequestExpired, 404);
        return new OidcCompleteOutcome(ClientRedirect(pending.RedirectUri!, pending.State, ("code", code)), null, 200);
    }

    /// <summary>Requested scopes with what the member and the node allow: develop needs the stored developer role, execute a test posture.</summary>
    private async Task<IReadOnlyList<McpScopeOffer>> OffersAsync(OidcPendingRequest pending, Guid userId, CancellationToken ct)
    {
        var requested = (pending.Scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var developer = requested.Contains(McpClaims.ScopeDevelop) && await developerAccess.HasDeveloperRoleAsync(userId, ct);
        var testPosture = OperatorAttestationPosture.Evaluate(configuration).Allowed;
        return McpClaims.SupportedScopes.Where(requested.Contains).Select(scope => scope switch
        {
            McpClaims.ScopeDevelop => new McpScopeOffer(scope, ScopeSentences[scope], false, developer, developer ? null : "You do not have developer access."),
            McpClaims.ScopeExecute => new McpScopeOffer(scope, ScopeSentences[scope], true, testPosture, testPosture ? null : "This node is not a test network."),
            _ => new McpScopeOffer(scope, ScopeSentences[scope], false, true, null),
        }).ToList();
    }

    private string FrontendBase => oidc.Value.FrontendBaseUrl.TrimEnd('/');

    private string FrontendError(string code) => QueryHelpers.AddQueryString($"{FrontendBase}/oidc/error", "code", code);

    // RFC 9207: iss is echoed so a client can detect mix-up attacks.
    private string ClientRedirect(string redirectUri, string? state, (string Name, string Value) result)
    {
        var parameters = new Dictionary<string, string?> { [result.Name] = result.Value, ["iss"] = oidc.Value.IssuerBase };
        if (state is not null) parameters["state"] = state;
        return QueryHelpers.AddQueryString(redirectUri, parameters);
    }

    private static string[] Prompt(OidcPendingRequest pending) => (pending.Prompt ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string? Single(IReadOnlyDictionary<string, string[]> query, string name)
        => query.TryGetValue(name, out var values) && values.Length == 1 && values[0].Length > 0 ? values[0] : null;
}
