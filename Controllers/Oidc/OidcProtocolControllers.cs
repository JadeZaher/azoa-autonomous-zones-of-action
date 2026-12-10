using System.Text;
using AZOA.WebAPI.Core.Diagnostics;
using AZOA.WebAPI.Core.Networking;
using AZOA.WebAPI.Models.Oidc;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.McpConnector;
using AZOA.WebAPI.Services.Oidc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace AZOA.WebAPI.Controllers.Oidc;

/// <summary>Shared helpers for the anonymous protocol surface; see Services/Oidc/AGENTS.md.</summary>
internal static class OidcControllerExtensions
{
    /// <summary>Single-or-multi valued request parameters as the services expect them.</summary>
    public static Dictionary<string, string[]> ToParameters(this IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> values)
        => values.ToDictionary(pair => pair.Key, pair => pair.Value.Select(v => v ?? string.Empty).ToArray(), StringComparer.Ordinal);

    public static void NoStore(this HttpResponse response)
    {
        response.Headers[HeaderNames.CacheControl] = "no-store";
        response.Headers[HeaderNames.Pragma] = "no-cache";
    }
}

/// <summary>Discovery document and JWKS: anonymous, credential-free, cacheable.</summary>
[ApiController]
[AllowAnonymous]
[CredentialFreePublicEndpoint]
[EnableCors(OidcCorsPolicyProvider.PublicPolicy)]
[EnableRateLimiting("financial")]
[SuppressDebugExceptionDetails]
public sealed class OidcDiscoveryController(IOidcSigningKeyService keys, IOptions<OidcOptions> options) : ControllerBase
{
    [HttpGet(".well-known/openid-configuration")]
    public IActionResult Discovery()
    {
        var issuer = options.Value.IssuerBase;
        Response.Headers[HeaderNames.CacheControl] = "public, max-age=300";
        return Ok(new Dictionary<string, object>
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = issuer + "/connect/authorize",
            ["token_endpoint"] = issuer + "/connect/token",
            ["userinfo_endpoint"] = issuer + "/connect/userinfo",
            ["jwks_uri"] = issuer + "/.well-known/jwks.json",
            ["end_session_endpoint"] = issuer + "/connect/endsession",
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["id_token_signing_alg_values_supported"] = new[] { "ES256" },
            ["subject_types_supported"] = new[] { "pairwise" },
            ["scopes_supported"] = OidcClaims.SupportedScopes,
            ["claims_supported"] = new[] { "sub", "iss", "aud", "azp", "iat", "exp", "nonce", "auth_time", "at_hash", "email", "email_verified", OidcClaims.AzoaId },
            ["prompt_values_supported"] = new[] { "login", "create", "consent" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none", "client_secret_basic" },
            ["request_parameter_supported"] = false,
            ["request_uri_parameter_supported"] = false,
            ["authorization_response_iss_parameter_supported"] = true,
        });
    }

    [HttpGet(".well-known/jwks.json")]
    public async Task<IActionResult> Jwks(CancellationToken ct)
    {
        var jwks = await keys.GetJwksAsync(ct);
        if (jwks.Keys.Count == 0)
        {
            // An empty set as 200 would make every relying party reject every token and cache that for minutes.
            Response.Headers[HeaderNames.RetryAfter] = "5";
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        Response.Headers[HeaderNames.CacheControl] = "public, max-age=300";
        return Ok(jwks);
    }
}

/// <summary>Authorization endpoint: validates, parks the request, 302s to the frontend.</summary>
[ApiController]
[AllowAnonymous]
[CredentialFreePublicEndpoint]
[EnableRateLimiting("financial")]
[SuppressDebugExceptionDetails]
public sealed class OidcAuthorizeController(IOidcAuthorizeService authorize, IOidcSignupService signup) : ControllerBase
{
    [HttpGet("connect/authorize")]
    public async Task<IActionResult> Authorize(CancellationToken ct)
    {
        Response.NoStore();
        return Redirect(await authorize.BeginAsync(Request.Query.ToParameters(), ct));
    }

    /// <summary>
    /// Client-scoped account creation: only for a live parked request with <c>prompt=create</c> whose client has
    /// <c>allowSignup</c>, once per request. This is not <c>/api/auth/register</c> and never reopens it.
    /// </summary>
    [HttpPost("connect/authorize/{requestId}/signup")]
    public async Task<IActionResult> SignUp(string requestId, [FromBody] ClientSignupRequest body, CancellationToken ct)
    {
        Response.NoStore();
        var outcome = await signup.SignUpAsync(requestId, body ?? new ClientSignupRequest(), RateLimitPartitionKey.Address(HttpContext.Connection.RemoteIpAddress), ct);
        return outcome.Created ? StatusCode(outcome.Status) : StatusCode(outcome.Status, new OidcErrorResponse { Error = outcome.Error! });
    }

    /// <summary>
    /// Zero-PII client-scoped keypair signup: verifies <c>AZOA-OIDC-WALLET-v1|{requestId}|{clientId}</c> over Ed25519
    /// (<c>did:key</c>/Solana/Algorand), P-256 (<c>es256</c>/<c>p256</c>) or secp256k1, claims <c>signup_claimed</c> once,
    /// creates or locates the pseudonymous wallet user even when <c>Registration:Enabled=false</c>, and returns a login token.
    /// </summary>
    [HttpPost("connect/authorize/{requestId}/wallet-signup")]
    public async Task<IActionResult> WalletSignUp(string requestId, [FromBody] ClientWalletSignupRequest body, CancellationToken ct)
    {
        Response.NoStore();
        var outcome = await signup.WalletSignUpAsync(
            requestId, body ?? new ClientWalletSignupRequest(), RateLimitPartitionKey.Address(HttpContext.Connection.RemoteIpAddress), ct);
        return outcome.Session is not null
            ? StatusCode(outcome.Status, outcome.Session)
            : StatusCode(outcome.Status, new OidcErrorResponse { Error = outcome.Error! });
    }

    /// <summary>Public subset the login page may show before sign-in.</summary>
    [HttpGet("connect/authorize/{requestId}")]
    public async Task<IActionResult> Describe(string requestId, CancellationToken ct)
    {
        Response.NoStore();
        return await authorize.GetPublicAsync(requestId, ct) is { } view
            ? Ok(view)
            : NotFound(new OidcErrorResponse { Error = OidcErrors.RequestExpired });
    }
}

/// <summary>Token endpoint (authorization_code + PKCE, and refresh_token for connector grants; form-encoded only).</summary>
[ApiController]
[AllowAnonymous]
[CredentialFreePublicEndpoint]
[EnableCors(OidcCorsPolicyProvider.ClientsPolicy)]
[EnableRateLimiting(OidcTokenController.RateLimitPolicy)]
[SuppressDebugExceptionDetails]
public sealed class OidcTokenController(IOidcTokenService tokens, McpBudget? budget = null, IOptions<McpConnectorOptions>? connector = null) : ControllerBase
{
    /// <summary>Per-address backstop only; the real budget is per client_id (and per grant for refresh), so shared egress IPs work.</summary>
    public const string RateLimitPolicy = "oauth-token";
    [HttpPost("connect/token")]
    public async Task<IActionResult> Token(CancellationToken ct)
    {
        Response.NoStore();
        if (!Request.HasFormContentType)
            return BadRequest(new OidcErrorResponse { Error = OidcErrors.InvalidRequest, ErrorDescription = "application/x-www-form-urlencoded required." });

        var form = await Request.ReadFormAsync(ct);
        string? Field(string name) => form.TryGetValue(name, out var values) && values.Count == 1 ? values[0] : null;

        var (basicId, basicSecret) = ReadBasicCredentials();
        if (form.TryGetValue("resource", out var resources) && resources.Count > 1)
            return BadRequest(new OidcErrorResponse { Error = "invalid_target", ErrorDescription = "One resource per token request." });
        var request = new OidcTokenRequest(
            Field("grant_type"), Field("code"), Field("redirect_uri"), Field("code_verifier"),
            basicId ?? Field("client_id"), basicSecret ?? Field("client_secret"),
            Field("refresh_token"), Field("resource"), Field("scope"));
        if (budget is not null && !string.IsNullOrEmpty(request.ClientId)
            && !budget.TryTake("token:client:" + request.ClientId, connector?.Value.TokenRequestsPerClientPerMinute ?? 600, TimeSpan.FromMinutes(1)))
        {
            Response.Headers[HeaderNames.RetryAfter] = "60";
            return StatusCode(StatusCodes.Status429TooManyRequests, new OidcErrorResponse { Error = "slow_down" });
        }
        var outcome = await tokens.ExchangeAsync(request, ct);

        if (outcome.Response is not null) return Ok(outcome.Response);
        if (outcome.Status == 401) Response.Headers[HeaderNames.WWWAuthenticate] = "Basic realm=\"azoa-oidc\"";
        return StatusCode(outcome.Status, new OidcErrorResponse { Error = outcome.Error!, ErrorDescription = outcome.Description });
    }

    // client_secret_basic: both parts are form-urlencoded before base64 (RFC 6749 §2.3.1).
    private (string? Id, string? Secret) ReadBasicCredentials()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return (null, null);
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
            var split = decoded.IndexOf(':');
            return split < 0 ? (null, null) : (Uri.UnescapeDataString(decoded[..split].Replace('+', ' ')), Uri.UnescapeDataString(decoded[(split + 1)..].Replace('+', ' ')));
        }
        catch (FormatException)
        {
            return (null, null);
        }
    }
}

/// <summary>Userinfo endpoint; every refusal is the same 401 <c>invalid_token</c>.</summary>
[ApiController]
[AllowAnonymous]
[CredentialFreePublicEndpoint]
[EnableCors(OidcCorsPolicyProvider.ClientsPolicy)]
[EnableRateLimiting("financial")]
[SuppressDebugExceptionDetails]
public sealed class OidcUserInfoController(IOidcUserInfoService userInfo) : ControllerBase
{
    [AcceptVerbs("GET", "POST")]
    [Route("connect/userinfo")]
    public async Task<IActionResult> UserInfo(CancellationToken ct)
    {
        Response.NoStore();
        var header = Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
        var outcome = string.IsNullOrEmpty(token) ? null : await userInfo.GetAsync(token, ct);
        if (outcome is not { IsValid: true })
        {
            Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer error=\"invalid_token\"";
            return Unauthorized(new OidcErrorResponse { Error = OidcErrors.InvalidToken });
        }
        return Ok(outcome.Claims);
    }
}

/// <summary>RP-initiated logout (design §2.6).</summary>
[ApiController]
[AllowAnonymous]
[CredentialFreePublicEndpoint]
[EnableRateLimiting("financial")]
[SuppressDebugExceptionDetails]
public sealed class OidcEndSessionController(IOidcEndSessionService endSession) : ControllerBase
{
    [AcceptVerbs("GET", "POST")]
    [Route("connect/endsession")]
    public async Task<IActionResult> EndSession(CancellationToken ct)
    {
        Response.NoStore();
        var parameters = Request.HasFormContentType ? (await Request.ReadFormAsync(ct)).ToParameters() : Request.Query.ToParameters();
        return Redirect(await endSession.BeginAsync(parameters, ct));
    }

    /// <summary>Called by the frontend after it cleared the local session; single use.</summary>
    [HttpPost("connect/endsession/{requestId}/complete")]
    public async Task<IActionResult> Complete(string requestId, CancellationToken ct)
    {
        Response.NoStore();
        return await endSession.CompleteAsync(requestId, ct) is { } redirect ? Ok(new RedirectResponse(redirect)) : NoContent();
    }
}
