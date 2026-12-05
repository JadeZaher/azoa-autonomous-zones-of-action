using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Services.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AZOA.WebAPI.Controllers;

/// <summary>Anonymous, cacheable answer to "how does this node take new accounts?"; see <c>Services/PlatformInvitations/AGENTS.md</c> §policy-endpoint.</summary>
[ApiController]
[Route("api/registration")]
[AllowAnonymous]
public sealed class RegistrationPolicyController(IConfiguration configuration, IHostEnvironment environment) : ControllerBase
{
    [HttpGet("policy")]
    [CredentialFreePublicEndpoint]
    public IActionResult Policy()
    {
        Response.Headers.CacheControl = "public, max-age=60";
        return Ok(new { mode = SelfRegistrationPolicy.ModeOf(configuration, environment).ToString() });
    }
}
