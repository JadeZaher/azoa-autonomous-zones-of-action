using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.OperatorAttestation;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Admin;

namespace AZOA.WebAPI.Services.OperatorAttestation;

/// <inheritdoc/>
public sealed class OperatorAttestationService(
    IOperatorVerificationAttestationStore store,
    IUserStore users,
    IApiKeyStore apiKeys,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<OperatorAttestationService> logger) : IOperatorAttestationService
{
    public const string RealValuePostureCode = "OPERATOR_ATTESTATION_REAL_VALUE_POSTURE";
    public const string TenantUnavailableCode = "OPERATOR_ATTESTATION_TENANT_UNAVAILABLE";
    public const string OperatorIdentityCode = "OPERATOR_ATTESTATION_OPERATOR_IDENTITY";
    public const int MaxReasonLength = 500;
    private const int DefaultLifetimeDays = 30;
    private const int MaxLifetimeDays = 90;
    private const string DisabledMessage = "Operator attestation is not enabled on this node.";
    private const string TestingOnlyMessage = "Testing only: operator-attested, not vendor-verified.";

    /// <inheritdoc/>
    public async Task<LiveOperatorAttestation?> GetLiveAsync(string kind, Guid subjectId, CancellationToken ct = default)
        => await ReadAsync(kind, subjectId, ct) is { Honoured: true } reading ? reading.Attestation : null;

    /// <inheritdoc/>
    public async Task<OperatorAttestationReading?> ReadAsync(string kind, Guid subjectId, CancellationToken ct = default)
    {
        var row = await store.GetAsync(kind, subjectId, ct);
        if (row is null || NotHonouredReason(row, clock.GetUtcNow()) is not null)
            return null;
        // Honour only while enabled AND non-real-value: flipping the node live strands every attestation.
        var honoured = OperatorAttestationPosture.IsEnabled(configuration) && OperatorAttestationPosture.Evaluate(configuration).Allowed;
        return new OperatorAttestationReading(
            new LiveOperatorAttestation(row.Kind, subjectId, VerificationSources.OperatorAttested, row.AttestedBy, row.AttestedAt, row.ExpiresAt),
            honoured);
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<OperatorAttestationView>> AttestAsync(string kind, Guid subjectId,
        AttestVerificationRequest request, OperatorActor actor, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var posture = OperatorAttestationPosture.Evaluate(configuration);
        var reason = request.Reason?.Trim();

        async Task<AZOAResult<OperatorAttestationView>> Refuse(string code, string message, string errorCode)
        {
            await store.AppendAuditAsync(NewAudit("attest", "refused", code, kind, subjectId, actor, reason, request.ExpiresAt, posture.Label), ct);
            logger.LogWarning("Operator attestation refused: {Kind} {SubjectId} by {Actor} ({Code}).", kind, subjectId, actor.AuditActor, code);
            return AZOAResult<OperatorAttestationView>.FailureWithCode(message, errorCode);
        }

        // A disabled feature is a plain 404, not an auditable decision (no row for arbitrary ids).
        if (!OperatorAttestationPosture.IsEnabled(configuration))
            return AZOAResult<OperatorAttestationView>.FailureWithCode(DisabledMessage, AzoaErrorCodes.NotFound);
        if (!posture.Allowed)
            return await Refuse(RealValuePostureCode, $"Operator attestation is refused: this node is in a real-value posture ({posture.Label}).", AzoaErrorCodes.Forbidden);
        if (string.IsNullOrEmpty(reason) || reason.Length > MaxReasonLength || reason.Any(char.IsControl))
            return await Refuse("INVALID_REASON", $"A reason of 1-{MaxReasonLength} characters is required.", AzoaErrorCodes.InvalidRequest);

        var defaultDays = Math.Clamp(configuration.GetValue<int?>(OperatorAttestationPosture.DefaultLifetimeDaysKey) ?? DefaultLifetimeDays, 1, MaxLifetimeDays);
        var maxDays = Math.Clamp(configuration.GetValue<int?>(OperatorAttestationPosture.MaxLifetimeDaysKey) ?? MaxLifetimeDays, defaultDays, 365);
        var expiresAt = request.ExpiresAt ?? now.AddDays(defaultDays);
        if (expiresAt <= now || expiresAt > now.AddDays(maxDays))
            return await Refuse("INVALID_EXPIRY", $"expiresAt must be in the future and within {maxDays} days.", AzoaErrorCodes.InvalidRequest);

        var subject = await CheckSubjectAsync(kind, subjectId, ct);
        if (subject is { } refusal)
            return await Refuse(refusal.Code, refusal.Message, refusal.ErrorCode);

        var existing = await store.GetAsync(kind, subjectId, ct);
        if (request.ExpectedVersion is { } expectedVersion && existing?.Version != expectedVersion)
            return await Refuse("VERSION_CONFLICT", "The attestation changed; read it and retry.", AzoaErrorCodes.Conflict);

        var candidate = new OperatorVerificationAttestation
        {
            Id = SurrealOperatorVerificationAttestationStore.RecordKey(kind, subjectId),
            Kind = kind,
            SubjectId = subjectId.ToString("N"),
            Reason = reason,
            AttestedBy = actor.AuditActor,
            AttestedAt = now,
            ExpiresAt = expiresAt,
            Posture = posture.Label,
            Version = (existing?.Version ?? -1) + 1,
        };
        var audit = NewAudit("attest", "ok", null, kind, subjectId, actor, reason, expiresAt, posture.Label);
        if (!await store.TryAttestAsync(candidate, existing?.Version, audit, ct))
            return await Refuse("VERSION_CONFLICT", "The attestation changed concurrently; read it and retry.", AzoaErrorCodes.Conflict);

        logger.LogWarning("Operator attestation created: {Kind} {SubjectId} by {Actor} until {ExpiresAt}.", kind, subjectId, actor.AuditActor, expiresAt);
        return AZOAResult<OperatorAttestationView>.Success(ToView(candidate, now, posture,
            $"{TestingOnlyMessage} The subject is now treated as verified until {expiresAt:O}."));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<OperatorAttestationView>> WithdrawAsync(string kind, Guid subjectId,
        WithdrawVerificationAttestationRequest request, OperatorActor actor, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var posture = OperatorAttestationPosture.Evaluate(configuration);
        var reason = request.Reason?.Trim();

        async Task<AZOAResult<OperatorAttestationView>> Refuse(string code, string message, string errorCode)
        {
            if (OperatorAttestationPosture.IsEnabled(configuration))
                await store.AppendAuditAsync(NewAudit("withdraw", "refused", code, kind, subjectId, actor, reason, null, posture.Label), ct);
            logger.LogWarning("Operator attestation withdrawal refused: {Kind} {SubjectId} by {Actor} ({Code}).", kind, subjectId, actor.AuditActor, code);
            return AZOAResult<OperatorAttestationView>.FailureWithCode(message, errorCode);
        }

        // Withdrawal stays available while the feature is off, so a live row cannot revive on re-enable.
        if (string.IsNullOrEmpty(reason) || reason.Length > MaxReasonLength || reason.Any(char.IsControl))
            return await Refuse("INVALID_REASON", $"A reason of 1-{MaxReasonLength} characters is required.", AzoaErrorCodes.InvalidRequest);
        var current = await store.GetAsync(kind, subjectId, ct);
        if (current is null)
            return await Refuse("NOT_ATTESTED", "No attestation exists for this subject.", AzoaErrorCodes.NotFound);
        if (current.WithdrawnAt is not null)
            return AZOAResult<OperatorAttestationView>.Success(ToView(current, now, posture, "Already withdrawn; no change."));
        if (request.ExpectedVersion is { } expectedVersion && current.Version != expectedVersion)
            return await Refuse("VERSION_CONFLICT", "The attestation changed; read it and retry.", AzoaErrorCodes.Conflict);

        var audit = NewAudit("withdraw", "ok", null, kind, subjectId, actor, reason, current.ExpiresAt, posture.Label);
        if (!await store.TryWithdrawAsync(current, actor.AuditActor, reason, now, audit, ct))
            return await Refuse("VERSION_CONFLICT", "The attestation changed concurrently; read it and retry.", AzoaErrorCodes.Conflict);

        logger.LogWarning("Operator attestation withdrawn: {Kind} {SubjectId} by {Actor}.", kind, subjectId, actor.AuditActor);
        var withdrawn = (await store.GetAsync(kind, subjectId, ct))!;
        return AZOAResult<OperatorAttestationView>.Success(ToView(withdrawn, now, posture,
            "Withdrawn. The subject is back to whatever vendor verification it holds; none is created or removed."));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<OperatorAttestationView>> GetAsync(string kind, Guid subjectId, CancellationToken ct = default)
    {
        if (!OperatorAttestationPosture.IsEnabled(configuration))
            return AZOAResult<OperatorAttestationView>.FailureWithCode(DisabledMessage, AzoaErrorCodes.NotFound);
        var row = await store.GetAsync(kind, subjectId, ct);
        return row is null
            ? AZOAResult<OperatorAttestationView>.FailureWithCode("No attestation exists for this subject.", AzoaErrorCodes.NotFound)
            : AZOAResult<OperatorAttestationView>.Success(ToView(row, clock.GetUtcNow(), OperatorAttestationPosture.Evaluate(configuration), null));
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<IReadOnlyList<OperatorAttestationView>>> ListAsync(string? kind, CancellationToken ct = default)
    {
        if (!OperatorAttestationPosture.IsEnabled(configuration))
            return AZOAResult<IReadOnlyList<OperatorAttestationView>>.FailureWithCode(DisabledMessage, AzoaErrorCodes.NotFound);
        var now = clock.GetUtcNow();
        var posture = OperatorAttestationPosture.Evaluate(configuration);
        var rows = await store.ListAsync(kind, ct);
        return AZOAResult<IReadOnlyList<OperatorAttestationView>>.Success(rows.Select(row => ToView(row, now, posture, null)).ToList());
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<IReadOnlyList<OperatorAttestationAuditView>>> ListAuditAsync(string? kind, Guid? subjectId, int limit, CancellationToken ct = default)
    {
        if (!OperatorAttestationPosture.IsEnabled(configuration))
            return AZOAResult<IReadOnlyList<OperatorAttestationAuditView>>.FailureWithCode(DisabledMessage, AzoaErrorCodes.NotFound);
        var rows = await store.ListAuditAsync(kind, subjectId, limit, ct);
        return AZOAResult<IReadOnlyList<OperatorAttestationAuditView>>.Success(rows.Select(row => new OperatorAttestationAuditView(
            row.Action, row.Outcome, row.RefusalCode, row.Kind, row.SubjectId, row.Actor, row.Reason, row.ExpiresAt, row.Posture, row.OccurredAt)).ToList());
    }

    private async Task<(string Code, string Message, string ErrorCode)?> CheckSubjectAsync(string kind, Guid subjectId, CancellationToken ct)
    {
        if (subjectId == Guid.Empty || subjectId == NodeOperatorIdentity.UserId)
            return (OperatorIdentityCode, "The node operator identity cannot be attested.", AzoaErrorCodes.Forbidden);
        var user = await users.GetByIdAsync(subjectId, ct);
        if (user.IsError || user.Result is null)
            return user.Code is null or AzoaErrorCodes.NotFound
                ? ("SUBJECT_NOT_FOUND", "The subject does not exist.", AzoaErrorCodes.NotFound)
                : throw new InvalidOperationException("The subject could not be read.");
        if (kind != AttestationKinds.Kyb)
            return null;
        // A tenant is an active principal holding an active tenant:provision key; a suspended tenant fails that check.
        var tenant = await TenantAuthority.CheckAsync(subjectId, users, apiKeys, clock.GetUtcNow(), ct);
        return tenant is { IsError: false, Result: true }
            ? null
            : (TenantUnavailableCode, "The tenant is suspended or has no active provisioning key.", AzoaErrorCodes.Conflict);
    }

    private static string? NotHonouredReason(OperatorVerificationAttestation row, DateTimeOffset now)
        => row.WithdrawnAt is not null ? "withdrawn" : row.ExpiresAt <= now ? "expired" : null;

    private OperatorAttestationView ToView(OperatorVerificationAttestation row, DateTimeOffset now,
        OperatorAttestationPostureDecision posture, string? message)
    {
        var notHonoured = NotHonouredReason(row, now)
            ?? (!OperatorAttestationPosture.IsEnabled(configuration) ? "disabled" : posture.Allowed ? null : "real-value-posture");
        var state = row.WithdrawnAt is not null ? "withdrawn" : row.ExpiresAt <= now ? "expired" : "attested";
        return new OperatorAttestationView(row.Kind, Guid.ParseExact(row.SubjectId, "N"), VerificationSources.OperatorAttested, state,
            notHonoured is null, notHonoured, row.Reason, row.AttestedBy, row.AttestedAt, row.ExpiresAt,
            row.WithdrawnAt, row.WithdrawnBy, row.WithdrawnReason, row.Version, row.Posture, true, message ?? TestingOnlyMessage);
    }

    private OperatorVerificationAttestationAudit NewAudit(string action, string outcome, string? refusalCode, string kind,
        Guid subjectId, OperatorActor actor, string? reason, DateTimeOffset? expiresAt, string posture)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            Action = action,
            Outcome = outcome,
            RefusalCode = refusalCode,
            Kind = kind,
            SubjectId = subjectId.ToString("N"),
            Actor = actor.AuditActor,
            Reason = reason is { Length: > 0 } ? reason[..Math.Min(reason.Length, MaxReasonLength)] : null,
            ExpiresAt = expiresAt,
            Posture = posture,
        };
}
