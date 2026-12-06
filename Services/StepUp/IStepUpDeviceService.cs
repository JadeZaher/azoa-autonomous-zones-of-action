// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.StepUp;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>Device enrolment and lifecycle. Subjects come from claims only; bodies never name a user.</summary>
public interface IStepUpDeviceService
{
    /// <summary>
    /// Mints a one-time enrolment token for the signed-in person. Requires a fresh login (<c>auth_time</c> window and exact
    /// <c>auth_cut</c>). A person who already has a device gets a pending <c>device.enrol</c> approval the token waits on.
    /// </summary>
    Task<AZOAResult<EnrolmentTokenResponse>> IssueEnrolmentTokenAsync(ClaimsPrincipal principal, CancellationToken ct);

    /// <summary>Own-user status of the <c>device.enrol</c> approval an enrolment token waits on; unknown or foreign ids are not found.</summary>
    Task<AZOAResult<EnrolmentStatusResponse>> GetEnrolmentStatusAsync(ClaimsPrincipal principal, string approvalId, CancellationToken ct);

    /// <summary>Anonymous redemption: validates the key set, spends the token once and returns the device token once.</summary>
    Task<AZOAResult<EnrolDeviceResponse>> EnrolAsync(EnrolDeviceRequest request, CancellationToken ct);

    /// <summary>The person's own devices.</summary>
    Task<AZOAResult<IReadOnlyList<DeviceSummary>>> ListAsync(ClaimsPrincipal principal, CancellationToken ct);

    /// <summary>Starts the delayed removal of an owned device (idempotent).</summary>
    /// <summary>The signed-in person's own device activity, newest first: added, removal requested, removed, each with the notification outcome.</summary>
    Task<AZOAResult<IReadOnlyList<DeviceEventView>>> ListEventsAsync(ClaimsPrincipal principal, CancellationToken ct);

    Task<AZOAResult<DeviceSummary>> RequestRemovalAsync(ClaimsPrincipal principal, string deviceId, CancellationToken ct);

    /// <summary>Cancels a pending removal.</summary>
    Task<AZOAResult<DeviceSummary>> CancelRemovalAsync(ClaimsPrincipal principal, string deviceId, CancellationToken ct);
}
