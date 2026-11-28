// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.HostedSessions;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Kyc;
using AZOA.WebAPI.Settings;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Kyc;

/// <summary>Registered AML screening source keys.</summary>
public static class KycScreeningSourceKeys
{
    public const string Identomat = "identomat";
    public const string Didit = "didit";
}

/// <summary>Machine-readable AML screening refusals; see Services/Kyc/AGENTS.md §screening-sources.</summary>
public static class KycScreeningErrorCodes
{
    public const string SourceUnconfigured = "AML_SCREENING_SOURCE_UNCONFIGURED";
    public const string EvidenceMissing = "AML_SCREENING_EVIDENCE_MISSING";
    public const string MonitoringUnavailable = "AML_MONITORING_UNAVAILABLE";
}

/// <summary>Everything a screening source may use: the verified subject, its lineage, and the authoritative outcome.</summary>
public sealed record KycScreeningRequest(
    Guid SubjectUserId,
    Guid? TenantId,
    string FullName,
    HostedSessionSubjectAttributes Subject,
    string LineageKey,
    HostedSession Session,
    HostedSessionOutcome Outcome);

/// <summary>One AML screening capability (Strategy pattern); every source must also monitor.</summary>
public interface IKycScreeningProvider
{
    /// <summary>Key recorded on every result and monitor row this source writes.</summary>
    string SourceKey { get; }

    /// <summary>Screens the verified subject and persists the verdict under <see cref="KycScreeningRequest.LineageKey"/>.</summary>
    Task<AZOAResult<KycScreeningResult>> ScreenAsync(KycScreeningRequest request, CancellationToken ct = default);

    /// <summary>Registers ongoing monitoring for the screened lineage; a source that cannot monitor must fail.</summary>
    Task<AZOAResult<KycScreeningMonitor>> RegisterMonitorAsync(
        KycScreeningRequest request, KycScreeningResult screened, CancellationToken ct = default);
}

/// <summary>Chooses the AML source for an approval from the KYC provider that produced it.</summary>
public interface IKycScreeningSourceResolver
{
    AZOAResult<IKycScreeningProvider> Resolve(string? providerKey, KycProvider provider);
}

/// <summary>Explicit mapping, then the provider's own AML capability, else fail closed. See Services/Kyc/AGENTS.md §screening-sources.</summary>
public sealed class KycScreeningSourceResolver : IKycScreeningSourceResolver
{
    private readonly IReadOnlyDictionary<string, IKycScreeningProvider> _sources;
    private readonly KycScreeningSettings _settings;

    public KycScreeningSourceResolver(IEnumerable<IKycScreeningProvider> sources, IOptions<KycSettings> options)
    {
        _sources = sources.ToDictionary(source => source.SourceKey, StringComparer.Ordinal);
        _settings = options.Value.Screening;
    }

    /// <summary>Adapter key a persisted provider discriminator belongs to.</summary>
    public static string? AdapterKeyFor(KycProvider provider) => provider switch
    {
        KycProvider.IDENTOMAT => IdentomatKycProviderService.ProviderKeyValue,
        KycProvider.DIDIT => DiditKycProviderService.ProviderKeyValue,
        KycProvider.VERIFF => "veriff",
        KycProvider.GENERIC_HOSTED => "generic-hosted",
        _ => null,
    };

    /// <summary>The vendor's own AML capability, only where this codebase implements one.</summary>
    public static string? NativeSourceFor(KycProvider provider) => provider switch
    {
        KycProvider.IDENTOMAT => KycScreeningSourceKeys.Identomat,
        KycProvider.DIDIT => KycScreeningSourceKeys.Didit,
        _ => null,
    };

    /// <inheritdoc/>
    public AZOAResult<IKycScreeningProvider> Resolve(string? providerKey, KycProvider provider)
    {
        var adapterKey = AdapterKeyFor(provider);
        var configured = Lookup(providerKey) ?? Lookup(adapterKey);
        var sourceKey = configured ?? NativeSourceFor(provider);
        return sourceKey is not null && _sources.TryGetValue(sourceKey, out var source)
            ? AZOAResult<IKycScreeningProvider>.Success(source)
            : AZOAResult<IKycScreeningProvider>.FailureWithCode(
                "No AML screening source is configured for this verification provider.",
                KycScreeningErrorCodes.SourceUnconfigured);
    }

    private string? Lookup(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        foreach (var pair in _settings.Sources)
            if (string.Equals(pair.Key.Trim(), key.Trim(), StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(pair.Value) ? null : pair.Value.Trim().ToLowerInvariant();
        return null;
    }
}

/// <summary>Adapter over <see cref="IIdentomatScreeningService"/>; issues exactly the pre-seam calls.</summary>
public sealed class IdentomatScreeningSource(IIdentomatScreeningService screening) : IKycScreeningProvider
{
    public string SourceKey => KycScreeningSourceKeys.Identomat;

    /// <inheritdoc/>
    public Task<AZOAResult<KycScreeningResult>> ScreenAsync(KycScreeningRequest request, CancellationToken ct = default)
        => screening.ScreenAsync(request.SubjectUserId, request.TenantId, request.FullName, request.Subject.Birthday, ct,
            lineageKey: request.LineageKey);

    /// <inheritdoc/>
    public Task<AZOAResult<KycScreeningMonitor>> RegisterMonitorAsync(
        KycScreeningRequest request, KycScreeningResult screened, CancellationToken ct = default)
        => screening.RegisterMonitorAsync(request.SubjectUserId, request.TenantId, request.FullName, request.Subject.Birthday,
            request.LineageKey, ct);
}

/// <summary>
/// Vendor verdicts and operator verdicts are separate streams over one lineage; this decides what a vendor change
/// writes into the row the gate reads. See Services/Kyc/AGENTS.md §aml-streams.
/// </summary>
public static class KycAmlStreams
{
    /// <summary>Policy version stamped on every operator Clear/Deny row.</summary>
    public const string OperatorPolicyVersion = "azoa-manual-review-v1";

    public static bool IsOperatorVerdict(KycScreeningResult? row)
        => row is not null && string.Equals(row.PolicyVersion, OperatorPolicyVersion, StringComparison.Ordinal);

    /// <summary>The vendor's own verdict on a vendor-stream row (legacy rows: their decision).</summary>
    public static KycScreeningDecision? VendorVerdict(KycScreeningResult? row)
        => row is null || IsOperatorVerdict(row) ? null
            : Enum.TryParse<KycScreeningDecision>(row.ProviderDecision, out var parsed) ? parsed : row.Decision;

    /// <summary>
    /// The effective decision for a CHANGED vendor verdict. Over an operator verdict, a vendor "clear" never clears on its
    /// own: it keeps an operator Clear and turns an operator Deny into MANUAL_REVIEW for the operator to re-decide.
    /// Adverse vendor verdicts always apply.
    /// </summary>
    public static KycScreeningDecision EffectiveDecision(KycScreeningDecision vendor, KycScreeningResult? latest)
        => vendor != KycScreeningDecision.NO_HIT || !IsOperatorVerdict(latest) ? vendor
            : latest!.Decision == KycScreeningDecision.NO_HIT ? KycScreeningDecision.NO_HIT : KycScreeningDecision.MANUAL_REVIEW;
}

/// <summary>A screening source whose monitoring updates arrive as authenticated provider callbacks.</summary>
public interface IKycScreeningMonitorRefresh
{
    /// <summary>Hosted adapter whose callback endpoint carries this source's monitoring updates.</summary>
    string CallbackAdapterKey { get; }

    /// <summary>
    /// Re-reads the authoritative screening for <paramref name="providerReference"/>. Success(false) means no
    /// monitor of this source owns that reference; Success(true) means the monitored lineages are current.
    /// </summary>
    Task<AZOAResult<bool>> RefreshAsync(string providerReference, CancellationToken ct = default);
}
