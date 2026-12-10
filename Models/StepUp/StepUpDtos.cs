// SPDX-License-Identifier: UNLICENSED

using System.Text.Json;

namespace AZOA.WebAPI.Models.StepUp;

/// <summary>Amount in minor units; <see cref="MinorUnits"/> is a decimal digit string.</summary>
public sealed record StepUpAmount(string MinorUnits, string Currency);

/// <summary>Relying-party request to ask a person to approve one exact action.</summary>
public sealed class CreateApprovalRequest
{
    public string ClientId { get; set; } = string.Empty;
    public string Sub { get; set; } = string.Empty;
    public string ActionKind { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public StepUpAmount? Amount { get; set; }
    public string ResourceType { get; set; } = string.Empty;
    public string ResourceId { get; set; } = string.Empty;

    /// <summary>Free-form RP detail; must be an object of strings, booleans, nulls, arrays and safe integers.</summary>
    public JsonElement? Detail { get; set; }
}

/// <summary>Allowlist projection returned to the relying party; never carries the AZOA user id.</summary>
public sealed record ApprovalCreatedResponse(string RequestId, DateTimeOffset ExpiresAt, string Status);

/// <summary>Pollable approval state and composite PQC signature bundle for the relying party.</summary>
public sealed record ApprovalStatusResponse(
    string RequestId,
    string Status,
    DateTimeOffset? DecidedAt,
    string Digest,
    string? RequestCanonical = null,
    IReadOnlyList<SignatureEntryDto>? Signatures = null,
    string? KeySetDigest = null);

/// <summary>One signature over the stored canonical request.</summary>
public sealed class SignatureEntryDto
{
    public string Alg { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public string Sig { get; set; } = string.Empty;
}

/// <summary>Device decision body.</summary>
public sealed class DeviceDecisionRequest
{
    public List<SignatureEntryDto> Signatures { get; set; } = [];
}

/// <summary>One enrolled public key; <see cref="PublicKey"/> is base64url.</summary>
public sealed class DeviceKeyDto
{
    public string Alg { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
}

/// <summary>Device enrolment body: the single-use token plus the public keys.</summary>
public sealed class EnrolDeviceRequest
{
    public string EnrolmentToken { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<DeviceKeyDto> Keys { get; set; } = [];
}

/// <summary>Shown once; the device token is never retrievable again.</summary>
public sealed record EnrolDeviceResponse(string DeviceId, string DeviceToken);

/// <summary>
/// Enrolment grant. <see cref="Token"/> is the one-time token; <see cref="ApprovalId"/> is set when a second
/// device must first be approved by an enrolled one, and <see cref="Fingerprint"/> is what that device shows.
/// </summary>
public sealed record EnrolmentTokenResponse(string Token, DateTimeOffset ExpiresAt, string? ApprovalId, string? Fingerprint);

/// <summary>Progress of the second-device approval an enrolment token waits on: pending | approved | rejected | expired.</summary>
public sealed record EnrolmentStatusResponse(string Status);

/// <summary>The person's own device list row; no key material beyond the algorithm names.</summary>
public sealed record DeviceSummary(string DeviceId, string Label, string State, DateTimeOffset? RemovalEffectiveAt,
    DateTimeOffset EnrolledAt, IReadOnlyList<string> Algorithms, DateTimeOffset? CanApproveFrom = null);

/// <summary>
/// One entry of the member's own device activity: <c>added</c>, <c>removal_requested</c> or <c>removed</c> (derived from the device's
/// removal time), with the outcome of the notification mail (<c>sent</c>, <c>failed</c>, <c>skipped</c>) where one was attempted.
/// </summary>
public sealed record DeviceEventView(string DeviceId, string DeviceLabel, string Event, string? Notification, DateTimeOffset OccurredAt);

/// <summary>A pending approval as the device renders and signs it: the parsed canonical request.</summary>
public sealed record DevicePendingApproval(string RequestId, JsonElement Request);
