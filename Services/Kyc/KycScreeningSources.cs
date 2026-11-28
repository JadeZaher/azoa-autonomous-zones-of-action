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
    public const string LineageTooLong = "AML_LINEAGE_TOO_LONG";
    public const string LineageChanged = "AML_LINEAGE_CHANGED";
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

    /// <summary>Newest rows a lineage read returns; reaching it fails closed (AML_LINEAGE_TOO_LONG).</summary>
    public const int LineageReadLimit = 1000;

    /// <summary>The one total order: store-assigned sequence (unsequenced = just written = newest), then time, then id.</summary>
    public static IReadOnlyList<KycScreeningResult> Ordered(IEnumerable<KycScreeningResult> rows)
        => rows.OrderBy(row => row.Sequence ?? long.MaxValue).ThenBy(row => row.ScreenedAt).ThenBy(row => row.CreatedDate)
            .ThenBy(row => row.Id, StringComparer.Ordinal).ToList();

    // An operator Clear healed out of order is not an operator verdict over the newer evidence; it reads as MANUAL_REVIEW.
    public static bool IsOperatorVerdict(KycScreeningResult? row)
        => row is not null && string.Equals(row.PolicyVersion, OperatorPolicyVersion, StringComparison.Ordinal)
            && !(row.HealedOutOfOrder == true && row.Decision == KycScreeningDecision.NO_HIT);

    /// <summary>The vendor's own verdict on a vendor-stream row (legacy rows: their decision).</summary>
    public static KycScreeningDecision? VendorVerdict(KycScreeningResult? row)
        => row is null || IsOperatorVerdict(row) ? null
            : Enum.TryParse<KycScreeningDecision>(row.ProviderDecision, out var parsed) ? parsed : row.Decision;

    /// <summary>
    /// The ONE precedence rule over a lineage's two streams (oldest first); the gate, the review desk and every writer
    /// read through it, so a wrongly written row cannot open a gate. Null when the lineage has no rows.
    /// See Services/Kyc/AGENTS.md §aml-streams for the table.
    /// </summary>
    public static KycScreeningDecision? Effective(IReadOnlyList<KycScreeningResult> lineage)
    {
        if (lineage.Count == 0) return null;
        // A row without its store-assigned order among ordered rows cannot be placed: fail closed.
        if (lineage.Any(row => row.Sequence is null) && lineage.Any(row => row.Sequence is not null))
            return KycScreeningDecision.MANUAL_REVIEW;
        var ordered = Ordered(lineage).ToList();
        var operatorIndex = ordered.FindLastIndex(IsOperatorVerdict);
        if (operatorIndex < 0) return Plain(ordered[^1]);
        var verdict = ordered[operatorIndex];
        var after = ordered.Skip(operatorIndex + 1).Select(Plain).ToList();
        if (after.Count == 0) return Plain(verdict);
        var latest = after[^1];
        // After a Deny nothing automatic is ever weaker than "needs a human": a vendor clear reopens review, never the gate.
        if (verdict.Decision != KycScreeningDecision.NO_HIT)
            return latest == KycScreeningDecision.NO_HIT ? KycScreeningDecision.MANUAL_REVIEW : KycScreeningDecision.HIT;
        // After a Clear, adverse vendor news applies; a later vendor clear cannot vouch for news the operator never saw.
        if (latest != KycScreeningDecision.NO_HIT) return latest;
        return after.Any(decision => decision != KycScreeningDecision.NO_HIT) ? KycScreeningDecision.MANUAL_REVIEW : KycScreeningDecision.NO_HIT;
    }

    /// <summary>Reads one lineage and returns its newest row plus the effective decision; error when unreadable.</summary>
    public static async Task<AZOAResult<(KycScreeningResult? Latest, KycScreeningDecision? Effective)>> ReadAsync(
        AZOA.WebAPI.Interfaces.Stores.IKycScreeningStore store, Guid userId, Guid? tenantId, string lineageKey, CancellationToken ct)
    {
        var rows = await store.GetLineageResultsAsync(userId, tenantId, lineageKey, ct);
        if (rows.IsError || rows.Result is null)
            return AZOAResult<(KycScreeningResult?, KycScreeningDecision?)>.FailureWithCode(
                rows.Message ?? "The AML screening ledger is unavailable.", rows.Code ?? AzoaErrorCodes.DependencyUnavailable);
        var lineage = rows.Result.Where(row => string.Equals(row.LineageKey, lineageKey, StringComparison.Ordinal)).ToList();
        return AZOAResult<(KycScreeningResult?, KycScreeningDecision?)>.Success(
            (Ordered(lineage).LastOrDefault(), Effective(lineage)));
    }

    /// <summary>
    /// For a database-side guard: whether the lineage is clear under <see cref="Effective"/>, and the head sequence the
    /// guard must still see inside its transaction (any newer write invalidates the evaluation).
    /// </summary>
    public static (bool Clear, long? Head) FenceFor(IReadOnlyList<KycScreeningResult> lineage)
        => (Effective(lineage) == KycScreeningDecision.NO_HIT, lineage.Max(row => row.Sequence));

    /// <summary>True only when the lineage's effective decision is NO_HIT.</summary>
    public static bool IsClear(IReadOnlyList<KycScreeningResult> lineage) => Effective(lineage) == KycScreeningDecision.NO_HIT;

    // A NO_HIT over a truncated hit list is not evidence of absence.
    // A marked (healed-out-of-order) clear is not evidence of absence either; adverse rows keep their meaning.
    private static KycScreeningDecision Plain(KycScreeningResult row)
        => row is { Decision: KycScreeningDecision.NO_HIT } && (row.ResultsTruncated || row.HealedOutOfOrder == true)
            ? KycScreeningDecision.MANUAL_REVIEW : row.Decision;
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

    /// <summary>
    /// Applies AML evidence the caller already read from one authoritative decision; null evidence means that read failed
    /// and counts as a miss. Same return contract as <see cref="RefreshAsync"/>; a miss is always an error (retry).
    /// </summary>
    Task<AZOAResult<bool>> ApplyAsync(string providerReference, HostedSessionAmlEvidence? evidence, CancellationToken ct = default);
}
