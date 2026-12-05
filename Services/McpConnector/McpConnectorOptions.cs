using System.Security.Claims;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>Bound <c>McpConnector</c> configuration section; see Services/McpConnector/AGENTS.md §config.</summary>
public sealed class McpConnectorOptions
{
    public const string SectionName = "McpConnector";

    /// <summary>Off by default; when off, <c>/mcp</c>, its metadata and metadata-document clients do not exist.</summary>
    public bool Enabled { get; set; }

    /// <summary>The canonical MCP URL: the RFC 8707 resource, the token audience and the transport endpoint.</summary>
    public string ResourceUrl { get; set; } = string.Empty;

    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan RefreshAbsoluteLifetime { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan RefreshIdleLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Stateless transport (default): load-balancer safe, but the SDK then cannot elicit; writes need <c>agreed</c>.</summary>
    public bool Stateless { get; set; } = true;

    /// <summary>Requests one access token may make per minute on <c>/mcp</c>.</summary>
    public int RequestsPerMinute { get; set; } = 120;

    /// <summary>Token-endpoint requests per client_id per minute (shared egress IPs make a per-address limit useless).</summary>
    public int TokenRequestsPerClientPerMinute { get; set; } = 600;

    /// <summary>Refreshes per grant per minute.</summary>
    public int RefreshesPerGrantPerMinute { get; set; } = 6;

    public McpClientMetadataLimits ClientMetadata { get; set; } = new();

    /// <summary>The resource URL without a trailing slash.</summary>
    public string Resource => ResourceUrl.Trim().TrimEnd('/');

    /// <summary>Scheme, host and port of <see cref="Resource"/>.</summary>
    public string Origin => Uri.TryCreate(Resource, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : string.Empty;

    /// <summary>The path <c>/mcp</c> is mapped at (the resource URL's path).</summary>
    public string Path => Uri.TryCreate(Resource, UriKind.Absolute, out var uri) && uri.AbsolutePath.Length > 1 ? uri.AbsolutePath.TrimEnd('/') : "/mcp";

    /// <summary>The RFC 9728 metadata URL advertised in <c>WWW-Authenticate</c>.</summary>
    public string ResourceMetadataUrl => Origin + "/.well-known/oauth-protected-resource";

    /// <summary>True when <paramref name="value"/> names this resource (case-insensitive scheme and host, trailing slash ignored).</summary>
    public bool IsResource(string? value)
        => value is not null && Uri.TryCreate(value.Trim().TrimEnd('/'), UriKind.Absolute, out var given)
           && Uri.TryCreate(Resource, UriKind.Absolute, out var own)
           && Uri.Compare(given, own, UriComponents.SchemeAndServer | UriComponents.Path | UriComponents.Query, UriFormat.UriEscaped, StringComparison.Ordinal) == 0
           && given.Fragment.Length == 0 && given.UserInfo.Length == 0;
}

/// <summary>Limits on fetching a client ID metadata document.</summary>
public sealed class McpClientMetadataLimits
{
    public int TimeoutSeconds { get; set; } = 5;
    public int MaxBytes { get; set; } = 64 * 1024;
    public int CacheSeconds { get; set; } = 300;

    /// <summary>Fetches allowed per host per minute (cache hits are free).</summary>
    public int FetchesPerHostPerMinute { get; set; } = 10;

    /// <summary>Uncached fetches per minute across all hosts (global bucket).</summary>
    public int FetchesPerMinute { get; set; } = 60;
}

/// <summary>Startup guard: an enabled connector needs an absolute https resource URL (loopback http is allowed for local runs).</summary>
public static class McpConnectorRuntimeSafety
{
    public static McpConnectorOptions GuardStartup(IConfiguration configuration)
    {
        var options = configuration.GetSection(McpConnectorOptions.SectionName).Get<McpConnectorOptions>() ?? new McpConnectorOptions();
        if (!options.Enabled) return options;
        if (!Uri.TryCreate(options.Resource, UriKind.Absolute, out var uri) || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            throw new InvalidOperationException("McpConnector:ResourceUrl must be an absolute https URL (e.g. https://api.example.com/mcp) when McpConnector:Enabled is true.");
        if (string.IsNullOrWhiteSpace(configuration["Oidc:Issuer"]))
            throw new InvalidOperationException("McpConnector needs Oidc:Issuer: this node is the connector's authorization server.");
        Positive(options.AccessTokenLifetime, nameof(options.AccessTokenLifetime));
        Positive(options.RefreshAbsoluteLifetime, nameof(options.RefreshAbsoluteLifetime));
        Positive(options.RefreshIdleLifetime, nameof(options.RefreshIdleLifetime));
        // Signing keys stay verifiable for Oidc:AccessTokenLifetime + KeyOverlap after rotation; a longer MCP token would outlive its key.
        var oidcAccess = configuration.GetValue("Oidc:AccessTokenLifetime", TimeSpan.FromMinutes(10));
        if (options.AccessTokenLifetime > oidcAccess)
            throw new InvalidOperationException("McpConnector:AccessTokenLifetime must not exceed Oidc:AccessTokenLifetime.");
        if (options.ClientMetadata.TimeoutSeconds is < 1 or > 30 || options.ClientMetadata.MaxBytes is < 1024 or > 1024 * 1024)
            throw new InvalidOperationException("McpConnector:ClientMetadata limits are out of range (timeout 1-30 s, size 1 KB-1 MB).");
        return options;
    }

    private static void Positive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero) throw new InvalidOperationException($"McpConnector:{name} must be positive (d.hh:mm:ss).");
    }
}

/// <summary>Connector scopes, the token kind and its claim names.</summary>
public static class McpClaims
{
    public const string TokenUseMcpAccess = "mcp_access";
    public const string GrantId = "fid";
    public const string ClientId = "client_id";

    /// <summary>Server-side claim carrying the pairwise subject the client sees (the token's <c>sub</c>).</summary>
    public const string PairwiseSubject = "mcp_sub";

    public const string ScopeRead = "mcp:read";
    public const string ScopeDevelop = AZOA.WebAPI.Core.AzoaScopes.DappDevelop;
    public const string ScopeExecute = AZOA.WebAPI.Core.AzoaScopes.ActionExecute;
    public const string ScopeOfflineAccess = "offline_access";

    public static readonly IReadOnlyList<string> SupportedScopes = [ScopeRead, ScopeDevelop, ScopeExecute, ScopeOfflineAccess];

    /// <summary>True when the principal was built from an MCP access token.</summary>
    public static bool IsMcpAccess(ClaimsPrincipal? principal)
        => principal?.FindFirst(AZOA.WebAPI.Core.AzoaClaims.TokenUse)?.Value == TokenUseMcpAccess;
}

/// <summary>Names of the <c>/mcp</c> authentication scheme, authorization policy and rate-limit policy.</summary>
public static class McpAccessAuthentication
{
    public const string SchemeName = "McpAccess";
    public const string PolicyName = "McpConnector";
    public const string RateLimitPolicy = "mcp-connector";
}
