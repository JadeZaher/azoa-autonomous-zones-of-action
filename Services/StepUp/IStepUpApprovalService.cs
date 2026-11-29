// SPDX-License-Identifier: UNLICENSED

using System.Text.Json.Nodes;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.StepUp;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>Everything needed to mint one approval row; built by the RP route, the guard and device enrolment.</summary>
public sealed record ApprovalSpec(
    string UserId,
    string DeviceId,
    string RequesterKind,
    string? ClientId,
    string? TenantId,
    string ActionKind,
    string Summary,
    string ResourceType,
    string ResourceId,
    string? AmountMinor,
    string? Currency,
    JsonObject? RelyingPartyDetail,
    JsonObject? ExtraDetail,
    string IdempotencyScope,
    string IdempotencyDigest);

/// <summary>Creates, serves, decides and publishes approvals. Failures are typed results with <see cref="StepUpErrorCodes"/> or protocol codes.</summary>
public interface IStepUpApprovalService
{
    /// <summary>Relying-party creation; foreign tenant and unknown client or subject are all <c>NOT_FOUND</c>.</summary>
    Task<AZOAResult<ApprovalCreatedResponse>> CreateForClientAsync(Guid tenantId, CreateApprovalRequest request,
        string? idempotencyKey, CancellationToken ct);

    /// <summary>Relying-party poll; lazily flips a due pending approval to expired.</summary>
    Task<AZOAResult<ApprovalStatusResponse>> GetForClientAsync(Guid tenantId, string requestId, CancellationToken ct);

    /// <summary>Idempotent mint of an approval row (used by the guard and device enrolment).</summary>
    Task<StepUpApproval> CreateAsync(ApprovalSpec spec, CancellationToken ct);

    /// <summary>The newest usable device of <paramref name="userId"/>, or null.</summary>
    Task<StepUpDevice?> FindActiveDeviceAsync(string userId, CancellationToken ct);

    /// <summary>Pending approvals for a device authenticated by its token.</summary>
    Task<AZOAResult<IReadOnlyList<DevicePendingApproval>>> ListForDeviceAsync(string deviceId, string? deviceToken, CancellationToken ct);

    /// <summary>Verifies the hybrid signatures against the stored request and approves.</summary>
    Task<AZOAResult<ApprovalStatusResponse>> DecideAsync(string deviceId, string? deviceToken, string requestId,
        IReadOnlyList<SignatureEntryDto> signatures, CancellationToken ct);

    /// <summary>Refusal is the safe direction, so it needs no signature.</summary>
    Task<AZOAResult<ApprovalStatusResponse>> RejectAsync(string deviceId, string? deviceToken, string requestId, CancellationToken ct);
}
