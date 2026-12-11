// SPDX-License-Identifier: UNLICENSED

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.StepUp;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>Pure device rules shared by the approval and device services.</summary>
public static class StepUpDeviceRules
{
    /// <summary>A device approves while active, or while a pending removal has not yet taken effect.</summary>
    public static bool IsUsable(StepUpDevice device, DateTimeOffset now)
        => device.State == "active" || (device.State == "removal_pending" && device.RemovalEffectiveAt > now);

    /// <summary>Separates the device id from the secret in a device token, so one header addresses and authenticates a device.</summary>
    public const char TokenSeparator = '.';

    /// <summary>Reads the device id a presented device token claims; authentication still needs the digest match.</summary>
    public static bool TryReadDeviceId(string? token, out string deviceId)
    {
        var split = token?.IndexOf(TokenSeparator) ?? -1;
        deviceId = split > 0 ? token![..split] : string.Empty;
        return split > 0;
    }

    /// <summary>Decodes the stored public keys; an undecodable stored key can never verify, so it is dropped to fail closed at policy.</summary>
    public static IReadOnlyList<EnrolledKey> ParseKeys(StepUpDevice device)
    {
        var keys = JsonSerializer.Deserialize<List<DeviceKeyDto>>(device.KeysJson) ?? [];
        var parsed = new List<EnrolledKey>();
        foreach (var key in keys)
            if (ApprovalVerifier.TryDecode(key.PublicKey, out var bytes))
                parsed.Add(new EnrolledKey(key.Alg, key.KeyId, bytes));
        return parsed;
    }
}

/// <inheritdoc/>
public sealed class StepUpDeviceService(
    IStepUpDeviceStore devices,
    IStepUpEnrolmentTokenStore tokens,
    IStepUpApprovalStore approvals,
    IStepUpApprovalService approvalService,
    ApprovalVerifier verifier,
    IUserStore users,
    IOptions<StepUpOptions> options,
    TimeProvider clock,
    AZOA.WebAPI.Services.Auth.OutboundMailService? mail = null,
    SurrealForge.Client.Query.ISurrealExecutor? auditLog = null,
    DeviceApprovalDelay? approvalDelay = null,
    AZOA.WebAPI.Services.Notifications.IMemberNotificationFanoutService? pushFanout = null) : IStepUpDeviceService
{
    /// <summary>
    /// Tells the member, by email, that a device was added to or is being removed from their account, and records the event and
    /// whether the notification went out (mail is best-effort; the audit row is not). Security review F6/R4b.
    /// </summary>
    private async Task NotifyAsync(string userId, string deviceId, string auditEvent, string kind, string subject, string text, CancellationToken ct)
    {
        string outcome;
        if (mail is not { SendsMail: true }) outcome = "mail_disabled";
        else if (!Guid.TryParseExact(userId, "N", out var id) || (await users.GetByIdAsync(id, ct)).Result is not { Email: { Length: > 0 } email }) outcome = "no_address";
        else
        {
            var message = new AZOA.WebAPI.Services.Auth.OutboundEmail(Guid.NewGuid(), kind, email, subject, text, System.Net.WebUtility.HtmlEncode(text));
            var sent = await mail.SendAsync(message, new AZOA.WebAPI.Models.MemberHandoffDelivery(email, subject, text), ct);
            outcome = sent.Status == AZOA.WebAPI.Services.Auth.EmailDispatchStatus.Sent ? "sent" : "failed";
        }
        if (auditLog is not null)
            (await auditLog.ExecuteAsync(SurrealForge.Client.Query.SurrealWriter.Create(new AZOA.WebAPI.Persistence.SurrealDb.Models.StepUpDeviceAudit
            {
                Id = Guid.NewGuid().ToString("N"), UserId = userId, DeviceId = deviceId, Event = auditEvent, Notification = outcome, OccurredAt = clock.GetUtcNow(),
            }), ct)).EnsureAllOk();
        if (pushFanout is not null && Guid.TryParseExact(userId, "N", out var pushUserId))
        {
            await pushFanout.SendPushAlertAsync(
                pushUserId,
                AZOA.WebAPI.Services.Notifications.NotificationAlertCategory.Security,
                new AZOA.WebAPI.Services.Notifications.WebPushNotificationPayload(subject, text, "/settings"),
                ct);
        }
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<EnrolmentTokenResponse>> IssueEnrolmentTokenAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var subject))
            return Fail<EnrolmentTokenResponse>("Sign in to add a device.", StepUpErrorCodes.Unauthorized);
        if (!await HasFreshLoginAsync(principal, subject, ct))
            return Fail<EnrolmentTokenResponse>("Sign in again to add a device.", StepUpErrorCodes.FreshLoginRequired);

        var userId = subject.ToString("N");
        var now = clock.GetUtcNow();
        var token = RandomToken();
        var digest = OpaqueTokenDigest.Compute(token);
        var existing = await approvalService.FindActiveDeviceAsync(userId, ct);
        var fingerprint = ApprovalEnvelope.TokenFingerprint(token);

        string? approvalId = null;
        if (existing is not null)
        {
            // Second device: an already-enrolled device must approve, seeing the fingerprint the new device shows.
            var approval = await approvalService.CreateAsync(new ApprovalSpec(userId, existing.Id, "azoa", null, ApprovalEnvelope.PlatformTenant,
                "device.enrol", "Add a new device", "device", fingerprint, null, null, null,
                new JsonObject { ["tokenFingerprint"] = fingerprint }, "azoa:" + userId, Sha256Hex(token)), ct);
            approvalId = approval.Id;
        }

        var expiresAt = now + options.Value.EnrolmentTokenTtl;
        await tokens.CreateAsync(new StepUpEnrolmentToken
        {
            Id = HexOf(digest),
            UserId = userId,
            ExpiresAt = expiresAt,
            ApprovalId = approvalId,
            CreatedAt = now,
        }, ct);
        return AZOAResult<EnrolmentTokenResponse>.Success(new EnrolmentTokenResponse(token, expiresAt, approvalId,
            approvalId is null ? null : fingerprint));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<EnrolmentStatusResponse>> GetEnrolmentStatusAsync(ClaimsPrincipal principal, string approvalId, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var subject))
            return Fail<EnrolmentStatusResponse>("Sign in to add a device.", StepUpErrorCodes.Unauthorized);
        var approval = await approvals.GetAsync(approvalId, ct);
        if (approval is null || approval.UserId != subject.ToString("N") || approval.ActionKind != "device.enrol")
            return Fail<EnrolmentStatusResponse>("No such approval.", StepUpErrorCodes.NotFound);
        var status = approval.Status switch
        {
            "approved" or "consumed" => "approved",
            "rejected" => "rejected",
            "expired" => "expired",
            _ => approval.ExpiresAt <= clock.GetUtcNow() ? "expired" : "pending",
        };
        return AZOAResult<EnrolmentStatusResponse>.Success(new EnrolmentStatusResponse(status));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<EnrolDeviceResponse>> EnrolAsync(EnrolDeviceRequest request, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (string.IsNullOrWhiteSpace(request.EnrolmentToken) || request.EnrolmentToken.Length > 256)
            return Fail<EnrolDeviceResponse>("The enrolment token is not valid.", StepUpErrorCodes.InvalidEnrolmentToken);
        var row = await tokens.GetAsync(HexOf(OpaqueTokenDigest.Compute(request.EnrolmentToken)), ct);
        if (row is null || row.ConsumedAt is not null || row.ExpiresAt <= now)
            return Fail<EnrolDeviceResponse>("The enrolment token is not valid.", StepUpErrorCodes.InvalidEnrolmentToken);

        // A token minted before the first device existed carries no approval; once any device is usable it must not enrol another.
        if (row.ApprovalId is null && await approvalService.FindActiveDeviceAsync(row.UserId, ct) is not null)
            return Fail<EnrolDeviceResponse>("The enrolment token is not valid.", StepUpErrorCodes.InvalidEnrolmentToken);

        var keyFailure = ValidateKeys(request, out var storedKeys);
        if (keyFailure is not null) return Fail<EnrolDeviceResponse>("The device keys are not acceptable.", keyFailure);

        if (row.ApprovalId is not null && !await ConsumeEnrolApprovalAsync(row, ct))
            return Fail<EnrolDeviceResponse>("The enrolment token is not valid.", StepUpErrorCodes.InvalidEnrolmentToken);
        if (!await tokens.TryConsumeAsync(row.Id, now, ct))
            return Fail<EnrolDeviceResponse>("The enrolment token is not valid.", StepUpErrorCodes.InvalidEnrolmentToken);

        var deviceId = Guid.NewGuid().ToString("N");
        var deviceToken = deviceId + StepUpDeviceRules.TokenSeparator + RandomToken();
        await devices.CreateAsync(new StepUpDevice
        {
            Id = deviceId,
            UserId = row.UserId,
            Label = request.Label.Trim(),
            KeysJson = JsonSerializer.Serialize(storedKeys),
            TokenDigest = OpaqueTokenDigest.Compute(deviceToken),
            EnrolledAt = now,
        }, ct);
        await NotifyAsync(row.UserId, deviceId, "enrolled", "device.enrolled", "A device was added to your AZOA account",
            $"The device \"{AZOA.WebAPI.Helpers.DisplayText.Clean(request.Label)}\" was added to your AZOA account at {now:u}. If this was not you, sign in and remove it now.", ct);
        return AZOAResult<EnrolDeviceResponse>.Success(new EnrolDeviceResponse(deviceId, deviceToken));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<IReadOnlyList<DeviceSummary>>> ListAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var subject))
            return Fail<IReadOnlyList<DeviceSummary>>("Sign in to list devices.", StepUpErrorCodes.Unauthorized);
        var now = clock.GetUtcNow();
        var list = new List<DeviceSummary>();
        foreach (var device in (await devices.ListForUserAsync(subject.ToString("N"), ct)).Where(device => StepUpDeviceRules.IsUsable(device, now)))
            list.Add(Summarise(device) with { CanApproveFrom = approvalDelay is null ? null : await approvalDelay.NotUsableUntilAsync(subject, device, ct) });
        return AZOAResult<IReadOnlyList<DeviceSummary>>.Success(list);
    }

    private const int MaxDeviceEvents = 100;

    /// <inheritdoc/>
    public async Task<AZOAResult<IReadOnlyList<DeviceEventView>>> ListEventsAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var subject))
            return Fail<IReadOnlyList<DeviceEventView>>("Sign in to see device activity.", StepUpErrorCodes.Unauthorized);
        var userId = subject.ToString("N");
        var owned = (await devices.ListForUserAsync(userId, ct)).ToDictionary(device => device.Id);
        var events = new List<DeviceEventView>();
        if (auditLog is not null)
            foreach (var row in await auditLog.QueryAsync<Persistence.SurrealDb.Models.StepUpDeviceAudit>(
                         SurrealForge.Client.Query.SurrealQuery<Persistence.SurrealDb.Models.StepUpDeviceAudit>.From().Where(audit => audit.UserId == userId)
                             .OrderByDescending(audit => audit.OccurredAt).Limit(MaxDeviceEvents), ct))
                events.Add(new(row.DeviceId, LabelOf(owned, row.DeviceId), row.Event == "enrolled" ? "added" : row.Event,
                    row.Notification is "sent" or "failed" ? row.Notification : "skipped", row.OccurredAt));
        var now = clock.GetUtcNow();
        foreach (var device in owned.Values.Where(device => device.State == "removal_pending" && device.RemovalEffectiveAt is { } effective && effective <= now))
            events.Add(new(device.Id, LabelOf(owned, device.Id), "removed", null, device.RemovalEffectiveAt!.Value));
        return AZOAResult<IReadOnlyList<DeviceEventView>>.Success(events.OrderByDescending(entry => entry.OccurredAt).Take(MaxDeviceEvents).ToList());
    }

    private static string LabelOf(Dictionary<string, StepUpDevice> owned, string deviceId)
        => AZOA.WebAPI.Helpers.DisplayText.Clean(owned.TryGetValue(deviceId, out var device) ? device.Label : "removed device");

    /// <inheritdoc/>
    public async Task<AZOAResult<DeviceSummary>> RequestRemovalAsync(ClaimsPrincipal principal, string deviceId, CancellationToken ct)
    {
        // A stolen, non-fresh session must not be able to start the removal clock (then enrol its own device).
        if (!AzoaClaims.TryGetSubjectId(principal, out var subject))
            return Fail<DeviceSummary>("Sign in to remove a device.", StepUpErrorCodes.Unauthorized);
        if (!await HasFreshLoginAsync(principal, subject, ct))
            return Fail<DeviceSummary>("Sign in again to remove a device.", StepUpErrorCodes.FreshLoginRequired);
        var device = await OwnedAsync(principal, deviceId, ct);
        if (device is null) return Fail<DeviceSummary>("No such device.", StepUpErrorCodes.NotFound);
        if (device.State == "removal_pending") return AZOAResult<DeviceSummary>.Success(Summarise(device));
        var effective = clock.GetUtcNow() + options.Value.RemovalDelay;
        if (!await devices.TryChangeStateAsync(device, "removal_pending", effective, ct))
            return Fail<DeviceSummary>("The device changed. Refresh and retry.", AzoaErrorCodes.Conflict);
        await NotifyAsync(device.UserId, device.Id, "removal_requested", "device.removal", "A device is being removed from your AZOA account",
            $"Removal of the device \"{AZOA.WebAPI.Helpers.DisplayText.Clean(device.Label)}\" was requested and takes effect at {effective:u}. If this was not you, sign in and cancel it.", ct);
        return AZOAResult<DeviceSummary>.Success(Summarise((await devices.GetAsync(device.Id, ct))!));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<DeviceSummary>> CancelRemovalAsync(ClaimsPrincipal principal, string deviceId, CancellationToken ct)
    {
        var device = await OwnedAsync(principal, deviceId, ct);
        if (device is null) return Fail<DeviceSummary>("No such device.", StepUpErrorCodes.NotFound);
        if (device.State == "active") return AZOAResult<DeviceSummary>.Success(Summarise(device));
        if (!await devices.TryChangeStateAsync(device, "active", null, ct))
            return Fail<DeviceSummary>("The device changed. Refresh and retry.", AzoaErrorCodes.Conflict);
        return AZOAResult<DeviceSummary>.Success(Summarise((await devices.GetAsync(device.Id, ct))!));
    }

    // The second-device approval is spent first (single winner); a token that then loses its own CAS is simply dead.
    private async Task<bool> ConsumeEnrolApprovalAsync(StepUpEnrolmentToken token, CancellationToken ct)
    {
        var approval = await approvals.GetAsync(token.ApprovalId!, ct);
        if (approval is null || approval.UserId != token.UserId || approval.ActionKind != "device.enrol"
            || approval.Status != "approved")
            return false;
        return await approvals.TryTransitionAsync(approval, "consumed", null, clock.GetUtcNow(), ct) is not null;
    }

    /// <summary>Exactly one key per required algorithm, nothing else, each well-formed for its suite.</summary>
    private string? ValidateKeys(EnrolDeviceRequest request, out List<DeviceKeyDto> stored)
    {
        stored = [];
        var label = request.Label?.Trim();
        if (string.IsNullOrEmpty(label) || label.Length > 80) return StepUpErrorCodes.InvalidRequest;
        var required = options.Value.RequiredAlgorithms;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in request.Keys)
        {
            if (!required.Contains(key.Alg) || verifier.Suite(key.Alg) is null) return "UNSUPPORTED_ALGORITHM";
            if (!seen.Add(key.Alg)) return StepUpErrorCodes.DuplicateAlgorithm;
            if (string.IsNullOrWhiteSpace(key.KeyId) || key.KeyId.Length > 128
                || !ApprovalVerifier.TryDecode(key.PublicKey, out var bytes)
                || !verifier.Suite(key.Alg)!.IsValidPublicKey(bytes))
                return StepUpErrorCodes.InvalidRequest;
            stored.Add(new DeviceKeyDto { Alg = key.Alg, KeyId = key.KeyId, PublicKey = key.PublicKey });
        }
        return required.All(seen.Contains) ? null : "POLICY_UNMET";
    }

    // Fresh login (MemberHandoff pattern), shared with the member approval gate.
    private Task<bool> HasFreshLoginAsync(ClaimsPrincipal principal, Guid subject, CancellationToken ct)
        => AZOA.WebAPI.Helpers.FreshLoginEvidence.IsFreshAsync(principal, subject, users, clock, options.Value.FreshLoginWindow, ct);

    private async Task<StepUpDevice?> OwnedAsync(ClaimsPrincipal principal, string deviceId, CancellationToken ct)
    {
        if (!AzoaClaims.TryGetSubjectId(principal, out var subject)) return null;
        var device = await devices.GetAsync(deviceId, ct);
        return device is not null && device.UserId == subject.ToString("N") && StepUpDeviceRules.IsUsable(device, clock.GetUtcNow())
            ? device : null;
    }

    private static DeviceSummary Summarise(StepUpDevice device) => new(device.Id, device.Label, device.State,
        device.RemovalEffectiveAt, device.EnrolledAt,
        (JsonSerializer.Deserialize<List<DeviceKeyDto>>(device.KeysJson) ?? []).Select(key => key.Alg).ToList());

    private static string RandomToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // Record id of a token row: the hex part of its "h1:" digest.
    private static string HexOf(string digest) => digest[OpaqueTokenDigest.V1Prefix.Length..];

    private static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static AZOAResult<T> Fail<T>(string message, string code) => AZOAResult<T>.FailureWithCode(message, code);
}
