using AZOA.WebAPI.Interfaces.HostedSessions;
using AZOA.WebAPI.Interfaces.Providers;
using AZOA.WebAPI.Models.HostedSessions;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Kyc;
using AZOA.WebAPI.Services.Kyc;

namespace AZOA.WebAPI.Services.HostedSessions;

/// <summary>Recovers persisted provider requests and dispatches authenticated callback triggers.</summary>
public sealed class HostedIdentityRecovery(IHostedProviderAttemptStore attempts, IHostedSessionStore sessions,
    IHostedSessionFlow flow, VeriffKycProviderService veriff, GenericHostedKycProviderService generic, IKycProviderRegistry registry,
    DiditKycProviderService? didit = null, IEnumerable<IKycScreeningMonitorRefresh>? monitors = null,
    IKycHostedRevocation? revocation = null)
{
    private readonly IReadOnlyDictionary<string, PreparedHostedKycProvider> _adapters =
        new PreparedHostedKycProvider?[] { veriff, generic, didit }.OfType<PreparedHostedKycProvider>()
            .ToDictionary(provider => provider.RecoveryAdapterKey, StringComparer.Ordinal);

    /// <summary>The prepared adapter registered under <paramref name="adapter"/>, or null; never a fallback.</summary>
    public PreparedHostedKycProvider? Resolve(string adapter) => _adapters.GetValueOrDefault(adapter);

    public async Task<HostedIdentityCallbackDisposition> CallbackAsync(string adapter, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var provider = Resolve(adapter);
        if (provider is null) return HostedIdentityCallbackDisposition.Ignored;
        var verified = provider.VerifyCallback(body, headers);
        if (verified.IsError || verified.Result is null || !HostedIdentityProtocol.SafeToken(verified.Result.EventId)) return HostedIdentityCallbackDisposition.Ignored;
        var attempt = await provider.FindCallbackAttemptAsync(verified.Result, ct);
        if (attempt is null)
        {
            // Not a KYC attempt of this adapter: it may be a monitored AML screening (e.g. a Didit standalone AML session).
            var refreshed = await RefreshMonitorAsync(adapter, verified.Result.ProviderSessionId, ct);
            return refreshed is true ? HostedIdentityCallbackDisposition.Processed : HostedIdentityCallbackDisposition.Retry;
        }
        var receipt = await attempts.AdmitCallbackAsync(new()
        {
            Id = HostedIdentityProtocol.Digest($"{adapter}:{attempt.Origin}:{verified.Result.EventId}"),
            AttemptId = attempt.Id, BodyDigest = HostedIdentityProtocol.Digest(body), ReceivedAt = DateTimeOffset.UtcNow,
        }, ct);
        if (receipt is null) return HostedIdentityCallbackDisposition.Retry;
        if (receipt.Processed) return HostedIdentityCallbackDisposition.Processed;
        var result = await RecoverAsync(attempt, verified.Result.ProviderSessionId, ct);
        if (!result.IsError) await attempts.CompleteCallbackAsync(receipt.Id, ct);
        return result.IsError ? HostedIdentityCallbackDisposition.Retry : HostedIdentityCallbackDisposition.Processed;
    }

    /// <summary>Applies AML evidence already read (null = the read failed); same tri-state as <see cref="RefreshMonitorAsync"/>.</summary>
    private async Task<bool?> ApplyMonitorAsync(string adapter, string reference, HostedSessionAmlEvidence? evidence, CancellationToken ct)
    {
        foreach (var monitor in monitors ?? [])
        {
            if (!string.Equals(monitor.CallbackAdapterKey, adapter, StringComparison.Ordinal)) continue;
            var applied = await monitor.ApplyAsync(reference, evidence, ct);
            if (applied.IsError) return false;
            if (applied.Result) return true;
        }
        return null;
    }

    /// <summary>True when a monitor refreshed, false on refresh failure, null when no monitor owns the reference.</summary>
    private async Task<bool?> RefreshMonitorAsync(string adapter, string reference, CancellationToken ct)
    {
        foreach (var monitor in monitors ?? [])
        {
            if (!string.Equals(monitor.CallbackAdapterKey, adapter, StringComparison.Ordinal)) continue;
            var refreshed = await monitor.RefreshAsync(reference, ct);
            if (refreshed.IsError) return false;
            if (refreshed.Result) return true;
        }
        return null;
    }

    public async Task<AZOAResult<HostedSession>> RecoverAsync(HostedProviderAttempt attempt, string? candidate, CancellationToken ct,
        Guid? operatorId = null, string? reason = null)
    {
        await attempts.ScheduleAsync(attempt.Id, DateTimeOffset.UtcNow.AddMinutes(2), false, ct);
        var located = await sessions.GetByIdAsync(Guid.ParseExact(attempt.Id, "N"), ct);
        if (located.IsError || located.Result is null) return AZOAResult<HostedSession>.Failure("The hosted admission is not available.");
        var session = located.Result;
        if (session.FlowKind != HostedSessionFlowKinds.Kyc || session.ProviderKey != attempt.ProviderKey
            || session.SubjectUserId != attempt.SubjectId || session.TenantId != attempt.TenantId)
            return AZOAResult<HostedSession>.Failure("The hosted admission authority changed.");
        var provider = Resolve(attempt.AdapterKey);
        if (provider is null) return AZOAResult<HostedSession>.Failure("The saved provider adapter is not registered.");
        if (session.State is HostedSessionStates.Completed or HostedSessionStates.Failed or HostedSessionStates.Abandoned)
        {
            if (candidate is not null && session.ProviderSessionId is not null)
            {
                if (candidate != session.ProviderSessionId) return AZOAResult<HostedSession>.Failure("The callback identifies another session.");
                // One authoritative read per callback feeds both the identity status and the AML refresh.
                if (session.State == HostedSessionStates.Completed && provider is IHostedPostCompletionStatus postCompletion)
                {
                    if (revocation is null) return AZOAResult<HostedSession>.Failure("Post-completion handling is not wired on this node.");
                    var read = await postCompletion.ReadPostCompletionAsync(candidate, ct);
                    if (read.IsError || read.Result is null)
                    {
                        await ApplyMonitorAsync(attempt.AdapterKey, candidate, null, ct); // counts a monitoring miss
                        return AZOAResult<HostedSession>.Failure("The completed session could not be re-read.");
                    }
                    // AML first: a failed AML write aborts before any identity transition, so a restore can never commit
                    // over a stale clear (the gate also re-reads the AML stream on its own).
                    var monitored = await ApplyMonitorAsync(attempt.AdapterKey, candidate, read.Result.Aml, ct);
                    if (monitored is false)
                        return AZOAResult<HostedSession>.Failure("The monitored AML screening could not be refreshed.");
                    var outcome = read.Result;
                    // "None" (AML-caused decline) needs proof the AML stream took the evidence; otherwise fail closed.
                    if (outcome.Action == KycPostCompletionAction.None && monitored is not true)
                        outcome = outcome.As(KycPostCompletionAction.Suspend, "provider-declined-aml-unapplied");
                    var transitioned = await revocation.ApplyPostCompletionAsync(session, outcome, ct);
                    if (transitioned.IsError) return AZOAResult<HostedSession>.Failure(transitioned.Message);
                    await attempts.ScheduleAsync(attempt.Id, DateTimeOffset.UtcNow, true, ct);
                    return AZOAResult<HostedSession>.Success(session);
                }
                // After completion a callback can only carry ongoing-monitoring news; the screening source re-reads it.
                var monitorRefreshed = await RefreshMonitorAsync(attempt.AdapterKey, candidate, ct);
                if (monitorRefreshed is false) return AZOAResult<HostedSession>.Failure("The monitored AML screening could not be refreshed.");
                if (monitorRefreshed is true)
                {
                    await attempts.ScheduleAsync(attempt.Id, DateTimeOffset.UtcNow, true, ct);
                    return AZOAResult<HostedSession>.Success(session);
                }
                var verified = await provider.FetchAuthoritativeOutcomeAsync(candidate, ct);
                if (verified.IsError) return AZOAResult<HostedSession>.Failure(verified.Message);
            }
            await attempts.ScheduleAsync(attempt.Id, DateTimeOffset.UtcNow, true, ct);
            return AZOAResult<HostedSession>.Success(session);
        }
        if (session.ProviderSessionId is null)
        {
            var current = session.TenantId is null ? registry.ResolveNodeDefault()
                : await registry.ResolveTenantAsync(Guid.ParseExact(session.TenantId, "N"), ct);
            if (current.IsError || current.Result is null || current.Result.Provider.ProviderKey != attempt.ProviderKey
                || current.Result.Provider.Provider != provider.Provider
                || current.Result.Settings.ApprovalPolicy.PolicyVersion != attempt.PolicyRevision)
                return AZOAResult<HostedSession>.Failure("The original identity attempt no longer has current provider and policy authority.");
            var created = candidate is null ? await provider.RecoverCreationAsync(session, ct)
                : await provider.RecoverCandidateAsync(session, candidate, ct);
            if (created.IsError || created.Result is null) return AZOAResult<HostedSession>.Failure(created.Message);
            if (candidate is not null && candidate != created.Result.ProviderSessionId)
                return AZOAResult<HostedSession>.Failure("The callback session does not match the authoritative attempt lookup.");
            located = await sessions.GetByIdAsync(Guid.ParseExact(attempt.Id, "N"), ct);
            if (located.IsError || located.Result is null) return AZOAResult<HostedSession>.Failure("The admission changed during recovery.");
            session = located.Result;
            if (session.ProviderSessionId is null)
            {
                var attached = operatorId is { } actor && !string.IsNullOrWhiteSpace(reason)
                    ? await sessions.ReconcileAdmissionAsync(session, actor, reason, created.Result, DateTimeOffset.UtcNow, ct)
                    : await sessions.TryAttachProviderSessionAsync(Guid.ParseExact(attempt.Id, "N"), session.StateVersion,
                    created.Result.ProviderSessionId, created.Result.ProviderCorrelationId, created.Result.RedirectUrl,
                    created.Result.ExpiresAt, session.CreationToken!, ct);
                if (attached.IsError || attached.Result is null) return AZOAResult<HostedSession>.Failure("The admission changed before attachment.");
                session = attached.Result;
            }
        }
        if (candidate is not null && candidate != session.ProviderSessionId)
            return AZOAResult<HostedSession>.Failure("The callback does not identify the saved provider session.");
        var refreshed = await flow.RefreshAsync(KycProviderRegistry.BindHostedProfile(attempt.ProviderKey, provider), Guid.ParseExact(attempt.Id, "N"), ct);
        if (refreshed.IsError) return AZOAResult<HostedSession>.Failure(refreshed.Message);
        return await sessions.GetByIdAsync(Guid.ParseExact(attempt.Id, "N"), ct);
    }
}
