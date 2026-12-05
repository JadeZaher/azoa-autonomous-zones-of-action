// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Providers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.OperatorAttestation;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.OperatorAttestation;
using AZOA.WebAPI.Settings;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Kyc;

/// <summary>
/// The KYC decision: current policy-bound identity approval AND a clear AML verdict for the same
/// attempt lineage. Value paths reach it only through the risk-hold-wrapped <see cref="IRealValueKycGate"/>
/// (directly or via <see cref="IValueAccessService"/>); see <c>Services/Kyc/AGENTS.md</c> §value gate.
/// </summary>
public sealed class KycGateService : IKycGateService, IRealValueKycGate
{
    private readonly IKycStore _store;
    private readonly IKycScreeningStore _screeningStore;
    private readonly IKycProviderService _provider;
    private readonly IKycProviderRegistry? _registry;
    private readonly KycSettings _settings;
    private readonly IHostEnvironment _environment;
    private readonly IOperatorAttestationReader? _attestations;
    private readonly IPlatformInviteAttestationReader? _inviteAttestations;

    public KycGateService(
        IKycStore store,
        IKycScreeningStore screeningStore,
        IKycProviderService provider,
        IOptions<KycSettings> settings,
        IHostEnvironment environment)
    {
        _store = store;
        _screeningStore = screeningStore;
        _provider = provider;
        _registry = null;
        _settings = settings.Value;
        _environment = environment;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public KycGateService(
        IKycStore store,
        IKycScreeningStore screeningStore,
        IKycProviderService provider,
        IKycProviderRegistry registry,
        IOptions<KycSettings> settings,
        IHostEnvironment environment,
        IOperatorAttestationReader? attestations = null,
        IPlatformInviteAttestationReader? inviteAttestations = null)
    {
        _attestations = attestations;
        _inviteAttestations = inviteAttestations;
        _store = store;
        _screeningStore = screeningStore;
        _provider = provider;
        _registry = registry;
        _settings = settings.Value;
        _environment = environment;
    }

    /// <inheritdoc/>
    public Task<AZOAResult<bool>> RequireVerifiedAsync(Guid userId)
        => RequireCoreAsync(userId, null, CancellationToken.None);

    /// <inheritdoc/>
    public Task<AZOAResult<bool>> RequireVerifiedAsync(Guid userId, Guid tenantId, CancellationToken ct = default)
        => RequireCoreAsync(userId, tenantId, ct);

    /// <inheritdoc/>
    public Task<AZOAResult<bool>> RequireCurrentApprovalAsync(Guid userId, CancellationToken ct = default)
        => RequireCoreAsync(userId, null, ct);

    /// <inheritdoc/>
    public Task<AZOAResult<bool>> RequireCurrentApprovalAsync(Guid userId, Guid tenantId, CancellationToken ct = default)
        => RequireCoreAsync(userId, tenantId, ct);

    /// <summary>The KYC layer alone (no reversal risk hold); <c>ValueGateDiagnostics</c> adds that layer for operators.</summary>
    public async Task<KycGateDiagnosis> DiagnoseKycAsync(Guid userId, Guid? tenantId, bool includeNodeScopeHolds, CancellationToken ct = default)
        => (await DiagnoseCoreAsync(userId, tenantId, includeNodeScopeHolds, ct)).Diagnosis;

    private async Task<AZOAResult<bool>> RequireCoreAsync(Guid userId, Guid? tenantId, CancellationToken ct)
    {
        var (diagnosis, fault) = await DiagnoseCoreAsync(userId, tenantId, true, ct);
        return diagnosis.Allowed ? AZOAResult<bool>.Success(true) : Denied(fault);
    }

    // The one KYC evaluation every gate entry point, the summary and the operator diagnosis share; see Services/Kyc/AGENTS.md §gate-diagnosis.
    private async Task<(KycGateDiagnosis Diagnosis, Exception? Fault)> DiagnoseCoreAsync(
        Guid userId, Guid? tenantId, bool includeNodeScopeHolds, CancellationToken ct)
    {
        if (userId == Guid.Empty)
            return (KycGateDiagnosis.Kyc(false, KycGateFactors.NoVerification), null);

        var latest = await LatestAsync(userId, tenantId, ct);
        if (latest.IsError)
            return (KycGateDiagnosis.Kyc(false, KycGateFactors.StoreUnreadable), latest.Exception);

        var authority = await ResolveAuthorityAsync(tenantId, ct);
        if (latest.Result is not null
            && !authority.IsError
            && authority.Result is not null
            && KycApprovalTrust.TryResolveCurrentProfile(
                authority.Result.Provider,
                authority.Result.Settings,
                _environment,
                out _,
                out var profile,
                out _)
            && profile.Provider != KycProvider.MANUAL
            && MatchesAuthority(latest.Result, authority.Result, profile)
            && KycApprovalTrust.IsCurrentApproval(latest.Result, profile, DateTimeOffset.UtcNow, out _))
        {
            // An approved vendor identity is decided by its AML answer alone: an attestation never masks an AML hold.
            var vendorHold = await VendorAmlHoldCauseAsync(userId, tenantId, latest.Result.AmlLineageKey, ct);
            return (vendorHold is null
                ? KycGateDiagnosis.Kyc(true, KycGateFactors.VendorApproved)
                : KycGateDiagnosis.Kyc(false, KycGateFactors.AmlHold, KycGateFactors.VendorApproved, vendorHold), null);
        }

        // Testing-only operator attestation: consulted after the vendor evidence, before any provider selection is required.
        var attested = _attestations is not null && await _attestations.GetLiveAsync(AttestationKinds.Kyc, userId, ct) is not null;
        // Invite attestation (every posture): never over a vendor REJECTED verdict or an AML hold; see Services/PlatformInvitations/AGENTS.md §gate.
        var invited = !attested && _inviteAttestations is not null && await _inviteAttestations.IsUsableAsync(userId, tenantId, ct);
        if (!attested && !invited)
            return (KycGateDiagnosis.Kyc(false, await IsVendorRejectedAsync(userId, tenantId, ct) ? KycGateFactors.VendorRejected : KycGateFactors.NoVerification), null);

        var source = attested ? KycGateFactors.OperatorAttestation : KycGateFactors.InviteAttestation;
        var hold = await AmlHoldGuard.HoldCauseAsync(_screeningStore, userId, tenantId, ct, includeNodeScopeHolds);
        return (hold is null ? KycGateDiagnosis.Kyc(true, source) : KycGateDiagnosis.Kyc(false, KycGateFactors.AmlHold, source, hold), null);
    }

    private async Task<bool> IsVendorRejectedAsync(Guid userId, Guid? tenantId, CancellationToken ct)
        => (await _store.GetLatestDecisiveSubmissionAsync(userId, tenantId, ct)) is { IsError: false, Result.Status: KycStatus.REJECTED };

    // See Services/Kyc/AGENTS.md: AML attempt lineage. Null when the vendor lineage is clear.
    private async Task<string?> VendorAmlHoldCauseAsync(Guid userId, Guid? tenantId, string? lineageKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(lineageKey)) return AmlHoldCauses.LineageNotCleared;
        // Precedence over the whole lineage, not the newest row: see Services/Kyc/AGENTS.md §aml-streams.
        var screening = await KycAmlStreams.ReadAsync(_screeningStore, userId, tenantId, lineageKey, ct);
        if (screening.IsError) return AmlHoldCauses.LedgerUnreadable;
        return screening.Result.Effective switch
        {
            KycScreeningDecision.NO_HIT => null,
            KycScreeningDecision.HIT => AmlHoldCauses.UnresolvedHit,
            _ => AmlHoldCauses.LineageNotCleared,
        };
    }

    private Task<AZOAResult<KycSubmission>> LatestAsync(Guid userId, Guid? tenantId, CancellationToken ct)
        => tenantId.HasValue || _registry is not null
            ? _store.GetLatestSubmissionAsync(userId, tenantId, ct)
            : _store.GetLatestSubmissionByUserAsync(userId, ct);

    private async Task<AZOAResult<KycProviderResolution>> ResolveAuthorityAsync(Guid? tenantId, CancellationToken ct)
    {
        if (tenantId.HasValue)
            return _registry is null
                ? AZOAResult<KycProviderResolution>.Failure(KycProviderReadinessCodes.SelectionRequired)
                : await _registry.ResolveTenantAsync(tenantId.Value, ct);
        return _registry?.ResolveNodeDefault()
            ?? AZOAResult<KycProviderResolution>.Success(new KycProviderResolution(
                _provider, _settings, null, 0, 0, _provider.ProviderKey));
    }

    private static bool MatchesAuthority(KycSubmission submission, KycProviderResolution resolution, KycApprovalProfile profile)
        => string.Equals(submission.ProviderKey, resolution.Provider.ProviderKey, StringComparison.Ordinal)
            && submission.ProviderSelectionVersion == resolution.SelectionVersion
            && submission.ProviderTrustRevision == resolution.TrustRevision
            && KycApprovalTrust.MatchesCurrentAttempt(submission, profile, out _);

    private static AZOAResult<bool> Denied(Exception? exception = null) => new()
    {
        IsError = true,
        Result = false,
        Message = KycAuthorizationError.Forbidden + KycAuthorizationError.VerificationRequiredMessage,
        Exception = exception,
    };
}
