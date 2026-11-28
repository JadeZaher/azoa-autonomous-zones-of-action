// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.StepUp;

/// <inheritdoc/>
public sealed class StepUpGuard(
    IStepUpApprovalService approvalService,
    IStepUpApprovalStore approvals,
    IOptions<StepUpOptions> options,
    TimeProvider clock) : IStepUpGuard
{
    /// <inheritdoc/>
    public async Task<StepUpGuardResult> RequireAsync(StepUpRequirement requirement, string? approvalId, CancellationToken ct)
    {
        var configured = options.Value;
        if (!configured.Enforcing || !configured.RequiredActions.Contains(requirement.ActionKind, StringComparer.Ordinal))
            return StepUpGuardResult.Allowed;

        if (!TryDeriveDigest(requirement, out _)) return new StepUpGuardResult(StepUpGuardOutcome.DetailRejected);

        var userId = requirement.UserId.ToString("N");
        var device = await approvalService.FindActiveDeviceAsync(userId, ct);
        if (device is null) return new StepUpGuardResult(StepUpGuardOutcome.DeviceRequired);

        return string.IsNullOrWhiteSpace(approvalId)
            ? await RequestApprovalAsync(requirement, userId, device.Id, ct)
            : await ConsumeApprovalAsync(requirement, userId, approvalId, ct);
    }

    /// <summary>Largest canonical detail one approval may carry; bigger batches are split as <c>batchId#1/3</c>.</summary>
    public const int MaxDetailBytes = 64 * 1024;

    /// <summary>Most entries in a detail's <c>lines</c> array.</summary>
    public const int MaxLines = 50;

    /// <summary>
    /// Re-derives the digest the device signs from the server-held requirement, applying the 50-line / 64 KiB limits.
    /// False for an oversize or non-canonical detail (floats, unsafe integers).
    /// </summary>
    public static bool TryDeriveDigest(StepUpRequirement requirement, out string digest)
    {
        digest = string.Empty;
        if (string.IsNullOrWhiteSpace(requirement.Tenant)) return false;
        var merged = ApprovalEnvelope.MergeDetail(requirement.Detail?.DeepClone() as JsonObject, requirement.Tenant, requirement.ResourceType,
            requirement.ResourceId, requirement.AmountMinor, requirement.Currency);
        if (merged["lines"] is JsonArray { Count: > MaxLines }) return false;
        try
        {
            if (StepUpCanonicalJson.SerializeToBytes(merged).Length > MaxDetailBytes) return false;
            digest = ApprovalEnvelope.DigestDetail(merged);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    // Idempotent on user + action + resource + amount + key, so a retry reuses the row instead of prompting twice.
    private async Task<StepUpGuardResult> RequestApprovalAsync(StepUpRequirement requirement, string userId, string deviceId, CancellationToken ct)
    {
        var scope = "azoa:" + userId;
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            userId, requirement.ActionKind, requirement.ResourceType, requirement.ResourceId,
            requirement.AmountMinor ?? string.Empty, requirement.Currency ?? string.Empty, requirement.IdempotencyKey))));
        var row = await approvalService.CreateAsync(new ApprovalSpec(userId, deviceId, "azoa", null, requirement.Tenant,
            requirement.ActionKind, requirement.Summary, requirement.ResourceType, requirement.ResourceId,
            requirement.AmountMinor, requirement.Currency, requirement.Detail?.DeepClone() as JsonObject, null, scope, digest), ct);
        // A finished approval for this key means the operation already ran or was refused: a new key is a new operation.
        return row.Status is "pending" or "approved"
            ? new StepUpGuardResult(StepUpGuardOutcome.ApprovalRequired, row.Id, row.ExpiresAt)
            : new StepUpGuardResult(StepUpGuardOutcome.Refused);
    }

    private async Task<StepUpGuardResult> ConsumeApprovalAsync(StepUpRequirement requirement, string userId, string approvalId, CancellationToken ct)
    {
        var row = await approvals.GetAsync(approvalId, ct);
        var matches = row is not null
            && row.RequesterKind == "azoa"
            && row.Status == "approved"
            && clock.GetUtcNow() < row.ExpiresAt
            && row.UserId == userId
            && row.TenantId == requirement.Tenant
            && row.ActionKind == requirement.ActionKind
            && row.ResourceType == requirement.ResourceType
            && row.ResourceId == requirement.ResourceId
            && row.AmountMinor == requirement.AmountMinor
            && row.Currency == requirement.Currency
            && TryDeriveDigest(requirement, out var derivedDigest)
            && string.Equals(row.Digest, derivedDigest, StringComparison.Ordinal);
        // Every mismatch, a lost single-use race and a missing row share one answer.
        if (!matches || await approvals.TryTransitionAsync(row!, "consumed", null, clock.GetUtcNow(), ct) is null)
            return new StepUpGuardResult(StepUpGuardOutcome.Refused);
        return new StepUpGuardResult(StepUpGuardOutcome.Allowed, row!.Id, row.ExpiresAt, row.Digest);
    }
}
