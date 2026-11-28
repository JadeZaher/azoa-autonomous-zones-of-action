using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace AZOA.WebAPI.Services.Oidc;

/// <summary>Bound <c>Oidc</c> configuration section; see Services/Oidc/AGENTS.md.</summary>
public sealed class OidcOptions
{
    public const string SectionName = "Oidc";

    public string Issuer { get; set; } = string.Empty;
    public string FrontendBaseUrl { get; set; } = string.Empty;
    public string PairwiseSecret { get; set; } = string.Empty;
    public TimeSpan CodeLifetime { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan IdTokenLifetime { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan PendingRequestLifetime { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan KeyRotationInterval { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan KeyOverlap { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Signup attempts allowed per source address per hour (client-scoped signup).</summary>
    public int SignupPerAddressPerHour { get; set; } = 20;

    /// <summary>Signup attempts allowed per OIDC client per hour.</summary>
    public int SignupPerClientPerHour { get; set; } = 200;

    /// <summary>Issuer without a trailing slash, the form used in every endpoint URL and the <c>iss</c> claim.</summary>
    public string IssuerBase => Issuer.TrimEnd('/');

    /// <summary>The userinfo endpoint, which is also the access-token audience.</summary>
    public string UserInfoEndpoint => IssuerBase + "/connect/userinfo";
}

/// <summary>Startup guard mirroring <c>ExternalAuthRuntimeSafety</c>.</summary>
public static class OidcRuntimeSafety
{
    private const int MinimumSecretBytes = 32;

    /// <summary>Stops the host in Staging/Production when the issuer, secret or frontend base is unusable; validates lifetimes everywhere.</summary>
    public static OidcOptions GuardStartup(IHostEnvironment environment, IConfiguration configuration)
    {
        var options = configuration.GetSection(OidcOptions.SectionName).Get<OidcOptions>() ?? new OidcOptions();
        RequirePositive(options.CodeLifetime, nameof(options.CodeLifetime));
        RequirePositive(options.AccessTokenLifetime, nameof(options.AccessTokenLifetime));
        RequirePositive(options.IdTokenLifetime, nameof(options.IdTokenLifetime));
        RequirePositive(options.PendingRequestLifetime, nameof(options.PendingRequestLifetime));
        RequirePositive(options.KeyRotationInterval, nameof(options.KeyRotationInterval));
        RequirePositive(options.KeyOverlap, nameof(options.KeyOverlap));

        // Allowlist, not denylist: any environment name other than a local/test one (Demo, QA, ...) gets the strict rules.
        if (environment.IsDevelopment() || environment.IsEnvironment("Testing") || environment.IsEnvironment("Test") || environment.IsEnvironment("IntegrationTest")) return options;

        if (!Uri.TryCreate(options.Issuer, UriKind.Absolute, out var issuer) || issuer.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Oidc:Issuer must be an absolute https URL outside Development/Test.");
        // Signing keys are sealed with Data Protection (azoa.oidc.signing-key.v1); an ephemeral ring orphans them on every restart.
        if (string.IsNullOrWhiteSpace(configuration["DataProtection:KeyRingPath"]))
            throw new InvalidOperationException("DataProtection:KeyRingPath must name durable storage outside Development/Test: OIDC signing keys are sealed with it.");
        if (Encoding.UTF8.GetByteCount(options.PairwiseSecret ?? string.Empty) < MinimumSecretBytes)
            throw new InvalidOperationException("Oidc:PairwiseSecret must be at least 32 bytes outside Development/Test.");
        if (!Uri.TryCreate(options.FrontendBaseUrl, UriKind.Absolute, out var frontend) || frontend.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Oidc:FrontendBaseUrl must be an absolute https URL outside Development/Test.");
        return options;
    }

    private static void RequirePositive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero)
            throw new InvalidOperationException($"Oidc:{name} must be positive (TimeSpan grammar is d.hh:mm:ss).");
    }
}

/// <summary>OIDC claim, token-use and scope names (the cross-lane contract of the design doc §7).</summary>
public static class OidcClaims
{
    public const string TokenUse = "token_use";
    public const string TokenUseAccess = "oidc_access";
    public const string TokenUseId = "oidc_id";
    public const string AzoaId = "azoa_id";
    public const string AccessTokenType = "at+jwt";
    public const string IdTokenType = "JWT";

    public const string ScopeOpenId = "openid";
    public const string ScopeEmail = "email";
    public const string ScopeProfile = "profile";
    public const string ScopeAzoa = "azoa";
    public static readonly IReadOnlyList<string> SupportedScopes = new[] { ScopeOpenId, ScopeEmail, ScopeProfile, ScopeAzoa };

    /// <summary>True when the principal carries an OIDC access or ID token's <c>token_use</c>.</summary>
    public static bool IsOidcToken(ClaimsPrincipal? principal)
    {
        var use = principal?.FindFirst(TokenUse)?.Value;
        return use is TokenUseAccess or TokenUseId;
    }
}

/// <summary>OAuth/OIDC error codes and frontend error codes.</summary>
public static class OidcErrors
{
    public const string InvalidRequest = "invalid_request";
    public const string InvalidClient = "invalid_client";
    public const string InvalidGrant = "invalid_grant";
    public const string InvalidToken = "invalid_token";
    public const string UnsupportedGrantType = "unsupported_grant_type";
    public const string UnsupportedResponseType = "unsupported_response_type";
    public const string AccessDenied = "access_denied";
    public const string ServerError = "server_error";

    /// <summary>Frontend <c>/oidc/error?code=</c> values for requests that must never be redirected.</summary>
    public const string UnknownClient = "unknown_client";
    public const string BadRedirectUri = "bad_redirect_uri";
    public const string RequestExpired = "request_expired";
}

/// <summary>Small hashing and encoding helpers shared by the OIDC services.</summary>
public static class OidcIds
{
    /// <summary>Lowercase hex SHA-256 of the pipe-joined parts; used for deterministic record ids.</summary>
    public static string Hash(params string[] parts)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts))));

    /// <summary>Record id of a single-use code: the hex part of its <see cref="OpaqueTokenDigest"/>.</summary>
    public static string CodeId(string code) => OpaqueTokenDigest.Compute(code)[OpaqueTokenDigest.V1Prefix.Length..];

    /// <summary>A fresh URL-safe random token of <paramref name="bytes"/> entropy bytes.</summary>
    public static string RandomToken(int bytes = 32) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    public static string Base64Url(ReadOnlySpan<byte> data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '='));
    }
}
