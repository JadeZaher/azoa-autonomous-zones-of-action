using AZOA.WebAPI.Core.Diagnostics;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.McpConnector;
using AZOA.WebAPI.Services.Oidc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace AZOA.WebAPI.Controllers.McpConnector;

/// <summary>RFC 9728 protected-resource metadata and RFC 8414 authorization-server metadata; 404 while the connector is off.</summary>
[ApiController]
[AllowAnonymous]
[CredentialFreePublicEndpoint]
[EnableCors(OidcCorsPolicyProvider.PublicPolicy)]
[SuppressDebugExceptionDetails]
public sealed class McpConnectorDiscoveryController(IOptions<McpConnectorOptions> connector, IOptions<OidcOptions> oidc) : ControllerBase
{
    /// <summary>The resource's metadata; also served at the path-suffixed form clients try first.</summary>
    [HttpGet(".well-known/oauth-protected-resource")]
    [HttpGet(".well-known/oauth-protected-resource/mcp")]
    public IActionResult ProtectedResource()
    {
        if (!connector.Value.Enabled) return NotFound();
        Response.Headers[HeaderNames.CacheControl] = "public, max-age=300";
        return Ok(new Dictionary<string, object>
        {
            ["resource"] = connector.Value.Resource,
            ["authorization_servers"] = new[] { oidc.Value.IssuerBase },
            ["scopes_supported"] = McpClaims.SupportedScopes,
            ["bearer_methods_supported"] = new[] { "header" },
            ["resource_name"] = McpAuthorizeService.ResourceName,
        });
    }

    /// <summary>Authorization-server metadata for OAuth clients; the OIDC discovery document stays as it is.</summary>
    [HttpGet(".well-known/oauth-authorization-server")]
    public IActionResult AuthorizationServer()
    {
        if (!connector.Value.Enabled) return NotFound();
        var issuer = oidc.Value.IssuerBase;
        Response.Headers[HeaderNames.CacheControl] = "public, max-age=300";
        return Ok(new Dictionary<string, object>
        {
            ["issuer"] = issuer,
            ["authorization_endpoint"] = issuer + "/connect/authorize",
            ["token_endpoint"] = issuer + "/connect/token",
            ["jwks_uri"] = issuer + "/.well-known/jwks.json",
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none", "client_secret_basic" },
            ["client_id_metadata_document_supported"] = true,
            ["scopes_supported"] = OidcClaims.SupportedScopes.Concat(McpClaims.SupportedScopes).ToArray(),
            ["authorization_response_iss_parameter_supported"] = true,
            ["resource_indicators_supported"] = true,
        });
    }
}
