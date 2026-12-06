using AZOA.WebAPI.Models.StepUp;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.StepUp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers.StepUp;

/// <summary>
/// Device enrolment and lifecycle. The only route that mints an enrolment token is <c>FirstPartyLogin</c>, which excludes
/// API keys, child tokens and node admins, so a first key can only come from the person's own AZOA session.
/// </summary>
[ApiController, Route("api/stepup")]
public sealed class StepUpDevicesController(IStepUpDeviceService devices) : ControllerBase
{
    /// <summary>Mints a one-time enrolment token; the body is ignored and the subject comes from claims.</summary>
    [HttpPost("enrolment-tokens"), Authorize(Policy = "FirstPartyLogin"), EnableRateLimiting("financial")]
    public async Task<IActionResult> IssueEnrolmentToken(CancellationToken ct)
        => StepUpHttp.Render(this, await devices.IssueEnrolmentTokenAsync(User, ct), StatusCodes.Status201Created);

    /// <summary>Polls the second-device approval an enrolment token waits on; the token itself was returned once at issue.</summary>
    [HttpGet("enrolment-tokens/{approvalId}"), Authorize(Policy = "FirstPartyLogin")]
    public async Task<IActionResult> EnrolmentStatus(string approvalId, CancellationToken ct)
        => StepUpHttp.Render(this, await devices.GetEnrolmentStatusAsync(User, approvalId, ct));

    /// <summary>Redeems the enrolment token once; returns the device token once.</summary>
    [HttpPost("devices"), AllowAnonymous, CredentialFreePublicEndpoint, EnableRateLimiting("financial")]
    public async Task<IActionResult> Enrol([FromBody] EnrolDeviceRequest request, CancellationToken ct)
        => StepUpHttp.Render(this, await devices.EnrolAsync(request, ct), StatusCodes.Status201Created);

    /// <summary>Lists the signed-in person's devices.</summary>
    [HttpGet("devices"), Authorize(Policy = "FirstPartyLogin")]
    public async Task<IActionResult> List(CancellationToken ct)
        => StepUpHttp.Render(this, await devices.ListAsync(User, ct));

    /// <summary>The signed-in person's own device activity (added, removal requested, removed, notification outcome); first-party session only.</summary>
    [HttpGet("devices/events"), Authorize(Policy = "FirstPartyLogin")]
    public async Task<IActionResult> Events(CancellationToken ct)
        => StepUpHttp.Render(this, await devices.ListEventsAsync(User, ct));

    /// <summary>Starts the delayed removal of a device.</summary>
    [HttpPost("devices/{deviceId}/removal"), Authorize(Policy = "FirstPartyLogin"), EnableRateLimiting("financial")]
    public async Task<IActionResult> RequestRemoval(string deviceId, CancellationToken ct)
        => StepUpHttp.Render(this, await devices.RequestRemovalAsync(User, deviceId, ct));

    /// <summary>Cancels a pending removal.</summary>
    [HttpDelete("devices/{deviceId}/removal"), Authorize(Policy = "FirstPartyLogin"), EnableRateLimiting("financial")]
    public async Task<IActionResult> CancelRemoval(string deviceId, CancellationToken ct)
        => StepUpHttp.Render(this, await devices.CancelRemovalAsync(User, deviceId, ct));
}
