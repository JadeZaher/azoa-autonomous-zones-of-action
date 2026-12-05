using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Managers;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.NodeAdmin;

namespace AZOA.WebAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
public class UserController : ControllerBase
{
    private readonly IUserManager _manager;
    private readonly IConfiguration? _configuration;
    private readonly IHostEnvironment? _environment;

    public UserController(
        IUserManager manager,
        IConfiguration? configuration = null,
        IHostEnvironment? environment = null)
    {
        _manager = manager;
        _configuration = configuration;
        _environment = environment;
    }

    /// <summary>
    /// Anonymous account creation. Gated by <see cref="SelfRegistrationPolicy"/>:
    /// this is the outer of two seams, and <c>UserManager.RegisterAsync</c> refuses
    /// again behind it so a non-HTTP caller inherits the same answer.
    /// </summary>
    [HttpPost("register")]
    [AllowAnonymous]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("financial")]
    public async Task<ActionResult<AZOAResult<UserProfileResponse>>> Register([FromBody] UserRegisterModel model, [FromQuery] AZOARequest? request)
    {
        if (SelfRegistrationPolicy.ModeOf(_configuration, _environment) == RegistrationMode.Closed)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                AZOAResult<UserProfileResponse>.FailureWithCode(SelfRegistrationPolicy.DisabledMessage, SelfRegistrationPolicy.DisabledCode));
        }

        var result = UserProfileResponse.From(await _manager.RegisterAsync(model, request));
        if (result.IsError && (PlatformInvitationErrorCodes.IsInvitationRefusal(result.Code) || result.Code == SelfRegistrationPolicy.DisabledCode))
            return StatusCode(StatusCodes.Status403Forbidden, result);
        if (result.IsError) return BadRequest(result);
        return Ok(result);
    }

    [HttpPost("login")]
    [AllowAnonymous]
    public async Task<ActionResult<AZOAResult<string>>> Login([FromBody] UserLoginModel model, [FromQuery] AZOARequest? request)
    {
        var result = await _manager.LoginAsync(model, request);
        if (result.IsError) return Unauthorized(result);
        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    [Authorize]
    public async Task<ActionResult<AZOAResult<object>>> Get(Guid id, [FromQuery] AZOARequest? request)
    {
        var result = await _manager.GetAsync(id, request);
        if (result.IsError || result.Result == null)
        {
            return NotFound(new AZOAResult<object> { IsError = result.IsError, Message = result.Message });
        }

        var callerId = GetUserIdFromClaims();
        var isSelf = callerId.HasValue && callerId.Value == id;
        var projected = isSelf ? (object)UserProfileResponse.From(result.Result) : PublicUserInfo.From(result.Result);

        return Ok(new AZOAResult<object> { IsError = false, Message = result.Message, Result = projected });
    }

    /// <summary>Node-wide user directory: operator only (QA M5), public projections only.</summary>
    [HttpGet]
    [Authorize(Policy = "Operator")]
    public async Task<ActionResult<AZOAResult<IEnumerable<PublicUserInfo>>>> GetAll([FromQuery] AZOARequest? request)
    {
        var result = await _manager.GetAllAsync(request);
        if (result.IsError || result.Result == null)
        {
            return Ok(new AZOAResult<IEnumerable<PublicUserInfo>> { IsError = result.IsError, Message = result.Message });
        }

        var projected = result.Result.Select(PublicUserInfo.From);
        return Ok(new AZOAResult<IEnumerable<PublicUserInfo>> { IsError = false, Message = result.Message, Result = projected });
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = "FirstPartyLogin")]
    public async Task<ActionResult<AZOAResult<UserProfileResponse>>> Update(Guid id, [FromBody] UserUpdateModel model, [FromQuery] AZOARequest? request)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();
        // Same answer as DELETE on a foreign id (QA L6): never a validation-shaped 400.
        if (id != userId.Value)
            return NotFound(AZOAResult<UserProfileResponse>.FailureWithCode("User not found.", AzoaErrorCodes.NotFound));

        var result = UserProfileResponse.From(await _manager.UpdateAsync(id, model, userId.Value, request));
        if (result.IsError) return BadRequest(result);
        return Ok(result);
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = "FirstPartyLogin")]
    public async Task<ActionResult<AZOAResponse>> Delete(Guid id, [FromQuery] AZOARequest? request)
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();

        var result = await _manager.DeleteAsync(id, userId.Value, request);
        if (result.IsError || !result.Result) return NotFound(result);
        return Ok(new AZOAResponse { Message = "User deleted." });
    }

    /// <summary>
    /// Server-side "logout everywhere": invalidates every live JWT for the
    /// authenticated user by bumping its AuthNotBefore watermark. The subject is
    /// taken from the token (never the body) per the IDOR rule.
    /// </summary>
    [HttpPost("logout")]
    [Authorize(Policy = "FirstPartyLogin")]
    public async Task<IActionResult> LogoutEverywhere()
    {
        var userId = GetUserIdFromClaims();
        if (userId == null) return Unauthorized();

        var result = await _manager.LogoutEverywhereAsync(userId.Value, HttpContext.RequestAborted);
        if (result.IsError) return NotFound(result);
        return Ok(result);
    }

    /// <summary>
    /// user-dapp-rbac: assign a user's DApp role. The target id is the ROUTE id
    /// (never the body). Authority: an operator (JWT-only operator:admin) may assign any
    /// role incl. manager (the operator-bootstrap path); a DApp manager may assign only
    /// developer/user. Ordinary users and developers are denied by the manager.
    /// operator:admin can never be assigned — DappRole only ranges over the
    /// AzoaDappRoles allowlist. See Controllers/AGENTS.md §user-dapp-rbac.
    /// </summary>
    [HttpPut("{id:guid}/dapp-role")]
    [Authorize(Policy = "DappRoleAssignment")]
    public async Task<ActionResult<AZOAResult<UserProfileResponse>>> AssignDappRole(
        Guid id, [FromBody] UserRoleAssignmentModel model)
    {
        // Manager authority = current dapp_role AND (first-party login or an explicit dapp:manage key).
        var result = UserProfileResponse.From(await _manager.AssignDappRoleAsync(
            id, model.Role, ActingIsOperator(), User.CanAssignDappRoles(), HttpContext.RequestAborted));

        if (result.IsError)
            return result.Message?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true
                ? NotFound(result)
                : StatusCode(StatusCodes.Status403Forbidden, result);

        return Ok(result);
    }

    private Guid? GetUserIdFromClaims()
    {
        var sub = User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                 ?? User?.FindFirst("sub")?.Value;
        return Guid.TryParse(sub, out var id) ? id : null;
    }

    /// <summary>
    /// Mirrors the "Operator" authorization policy (Program.cs): operator authority is
    /// JWT-only (an API-key principal is rejected outright) AND requires an explicit
    /// admin signal. Kept in lock-step with that policy — see Controllers/AGENTS.md.
    /// </summary>
    private bool ActingIsOperator()
    {
        if (string.Equals(User.FindFirst("AuthMethod")?.Value, "ApiKey", StringComparison.OrdinalIgnoreCase))
            return false;

        // A node admin reached this route only through DappRoleAssignment holding users.roles.assign (§route-permission-map).
        if (NodeAdminClaims.IsNodeAdmin(User))
            return HttpContext.TryGetOperatorActor(out _);

        return AzoaClaims.IsNodeOperator(User)
            && User.HasScope(AzoaScopes.Operator)
            && GetUserIdFromClaims() == AZOA.WebAPI.Services.Admin.NodeOperatorIdentity.UserId;
    }
}
