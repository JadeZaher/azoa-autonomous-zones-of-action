using System.Text.Encodings.Web;
using AZOA.WebAPI.Services.McpConnector;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace AZOA.WebAPI.Mcp;

/// <summary>
/// The only scheme <c>/mcp</c> accepts: a Bearer <c>mcp_access</c> token whose audience is this MCP URL. Login JWTs, API keys and
/// relying-party OIDC tokens fail here; a 401 carries the RFC 9728 <c>resource_metadata</c> challenge. See Mcp/AGENTS.md §auth.
/// </summary>
public sealed class McpAccessAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    IMcpTokenService tokens, IOptions<McpConnectorOptions> connector)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthenticateResult.NoResult();
        var token = header["Bearer ".Length..].Trim();
        if (token.Length == 0) return AuthenticateResult.NoResult();
        var access = await tokens.ValidateAccessAsync(token, Context.RequestAborted);
        return access is null
            ? AuthenticateResult.Fail("invalid_token")
            : AuthenticateResult.Success(new AuthenticationTicket(access.Principal, Scheme.Name));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync();
        var error = result.Failure is null ? string.Empty : "error=\"invalid_token\", ";
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers[HeaderNames.WWWAuthenticate] =
            $"Bearer {error}resource_metadata=\"{connector.Value.ResourceMetadataUrl}\", scope=\"{McpClaims.ScopeRead}\"";
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        Response.Headers[HeaderNames.WWWAuthenticate] =
            $"Bearer error=\"insufficient_scope\", resource_metadata=\"{connector.Value.ResourceMetadataUrl}\", scope=\"{McpClaims.ScopeRead}\"";
        return Task.CompletedTask;
    }
}
