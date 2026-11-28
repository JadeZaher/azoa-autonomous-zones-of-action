// SPDX-License-Identifier: UNLICENSED

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>Step-up error codes; Core/AzoaErrorCodes is outside this lane.</summary>
public static class StepUpErrorCodes
{
    /// <summary>403 body code for a money operation that needs a device approval.</summary>
    public const string StepUpRequired = "STEP_UP_REQUIRED";
    public const string NoEnrolledDevice = "NO_ENROLLED_DEVICE";
    public const string Expired = "EXPIRED";
    public const string AlreadyDecided = "ALREADY_DECIDED";
    public const string NotFound = "NOT_FOUND";
    public const string FreshLoginRequired = "FRESH_LOGIN_REQUIRED";
    public const string InvalidEnrolmentToken = "INVALID_ENROLMENT_TOKEN";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string DuplicateAlgorithm = "DUPLICATE_ALGORITHM";
    public const string Unauthorized = "UNAUTHORIZED";

    /// <summary>Header carrying an approval id into a guarded money route.</summary>
    public const string ApprovalHeader = "X-Azoa-StepUp-Approval";

    /// <summary>Header carrying the device bearer token.</summary>
    public const string DeviceTokenHeader = "X-Azoa-Device-Token";

    /// <summary>Scope an API key needs to create approvals (Core/AzoaScopes adds it out of lane).</summary>
    public const string RequestScope = "stepup:request";
}
