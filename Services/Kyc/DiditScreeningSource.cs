// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using System.Net;
using System.Text.Json;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Kyc;
using AZOA.WebAPI.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Kyc;

/// <summary>
/// Didit AML: the in-session <c>aml_screenings[]</c> for a Didit approval, a saved standalone <c>POST /v3/aml/</c>
/// screening for any other provider. Verdicts come from Didit's documented status field. See Services/Kyc/AGENTS.md §didit-aml.
/// </summary>
public sealed class DiditScreeningSource(
    DiditKycProviderService didit,
    IKycScreeningStore store,
    IKycTenantQuota quota,
    IOptions<KycSettings> options,
    ILogger<DiditScreeningSource>? logger = null,
    TimeProvider? clock = null) : IKycScreeningProvider, IKycScreeningMonitorRefresh
{
    public const string PolicyVersion = "didit-aml-status-v1";
    public const string SessionReference = "session";
    public const string StandaloneReference = "standalone";

    /// <summary>Vendor-stream marker for a report Didit could not be read back for; it never reads clear.</summary>
    public const string UnreadableVerdict = "UNREADABLE";

    private readonly ILogger _logger = logger ?? NullLogger<DiditScreeningSource>.Instance;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private int RetentionDays => Math.Clamp(options.Value.Identity.RetentionDays, 1, 3650);

    public string SourceKey => KycScreeningSourceKeys.Didit;
    public string CallbackAdapterKey => DiditKycProviderService.ProviderKeyValue;

    /// <inheritdoc/>
    public async Task<AZOAResult<KycScreeningResult>> ScreenAsync(KycScreeningRequest request, CancellationToken ct = default)
    {
        if (!didit.GetHostedCapabilities().Available)
            return AZOAResult<KycScreeningResult>.FailureWithCode("The Didit screening source is not fully configured.",
                AzoaErrorCodes.DependencyUnavailable);

        Assessment assessment;
        string reference;
        if (request.Outcome.AmlEvidence is { Source: DiditKycProviderService.ProviderKeyValue } evidence)
        {
            // In-session AML from the same authoritative decision that approved the identity.
            if (!string.Equals(evidence.ProviderReference, request.Session.ProviderSessionId, StringComparison.Ordinal))
                return AZOAResult<KycScreeningResult>.Failure("The AML evidence does not belong to this verification session.");
            assessment = AssessJson(evidence.ScreeningsJson);
            reference = evidence.ProviderReference;
        }
        else
        {
            if (!quota.TryConsume(request.TenantId, KycQuotaOperation.Screening))
                return new AZOAResult<KycScreeningResult> { IsError = true, Message = "This tenant's AML screening quota is exhausted.",
                    Code = AzoaErrorCodes.OperationNotAllowed, RetryAfterSeconds = quota.RetryAfterSeconds };
            var standalone = await ScreenStandaloneAsync(request, ct);
            if (standalone.IsError || standalone.Result is null)
                return AZOAResult<KycScreeningResult>.FailureWithCode(standalone.Message, standalone.Code ?? AzoaErrorCodes.DependencyUnavailable);
            (assessment, reference) = standalone.Result.Value;
        }

        if (assessment.Error is not null)
        {
            _logger.LogError("Didit AML evidence refused for verified identity {UserId}: {Code}.", request.SubjectUserId, assessment.Code);
            return AZOAResult<KycScreeningResult>.FailureWithCode(assessment.Error, assessment.Code!);
        }

        var now = _clock.GetUtcNow();
        return await store.SaveResultAsync(NewResult(assessment.Decision, assessment, reference, request.LineageKey,
            request.SubjectUserId == Guid.Empty ? null : request.SubjectUserId.ToString("N"),
            request.TenantId is null || request.TenantId == Guid.Empty ? null : request.TenantId.Value.ToString("N"),
            request.FullName.Trim(), Birthday(request.Subject.Birthday), null, now), ct);
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<KycScreeningMonitor>> RegisterMonitorAsync(
        KycScreeningRequest request, KycScreeningResult screened, CancellationToken ct = default)
    {
        // Didit monitors the screened session itself (monitoring was verified on it); the row lets its callbacks find this lineage.
        if (string.IsNullOrWhiteSpace(screened.ProviderReference) || screened.ScreeningSource != SourceKey)
            return AZOAResult<KycScreeningMonitor>.FailureWithCode("The Didit screening carried no monitorable reference.",
                KycScreeningErrorCodes.MonitoringUnavailable);
        var now = _clock.GetUtcNow();
        return await store.SaveMonitorAsync(new KycScreeningMonitor
        {
            Id = Guid.NewGuid().ToString("N"),
            ProviderMonitorId = screened.ProviderReference,
            ReferenceKind = request.Outcome.AmlEvidence is { Source: DiditKycProviderService.ProviderKeyValue } ? SessionReference : StandaloneReference,
            TenantScope = KycPersonKeyDeriver.ScopeValue(request.TenantId),
            LineageKey = request.LineageKey,
            ScreeningSource = SourceKey,
            SubjectUserId = request.SubjectUserId == Guid.Empty ? null : request.SubjectUserId.ToString("N"),
            TenantId = request.TenantId is null || request.TenantId == Guid.Empty ? null : request.TenantId.Value.ToString("N"),
            QueryFullName = request.FullName.Trim(),
            QueryBirthdayTimeFrom = Birthday(request.Subject.Birthday) ?? string.Empty,
            State = KycMonitorState.ACTIVE,
            RetentionExpiresAt = now.AddDays(RetentionDays),
            RegisteredAt = now,
            CreatedDate = now,
            ModifiedDate = now,
        }, ct);
    }

    /// <inheritdoc/>
    public Task<AZOAResult<bool>> RefreshAsync(string providerReference, CancellationToken ct = default)
        => RefreshCoreAsync(providerReference, null, fetch: true, ct);

    /// <inheritdoc/>
    public Task<AZOAResult<bool>> ApplyAsync(string providerReference, AZOA.WebAPI.Models.HostedSessions.HostedSessionAmlEvidence? evidence,
        CancellationToken ct = default)
        => RefreshCoreAsync(providerReference, evidence, fetch: false, ct);

    // fetch=false: the caller already read the decision once (evidence null = that read failed, a miss).
    private async Task<AZOAResult<bool>> RefreshCoreAsync(string providerReference,
        AZOA.WebAPI.Models.HostedSessions.HostedSessionAmlEvidence? evidence, bool fetch, CancellationToken ct)
    {
        if (!Guid.TryParse(providerReference, out var sessionId)) return AZOAResult<bool>.Success(false);
        var canonical = sessionId.ToString("D");
        var known = await store.GetMonitorsByProviderIdAsync(canonical, ct);
        if (known.IsError) return AZOAResult<bool>.FailureWithCode(known.Message, AzoaErrorCodes.DependencyUnavailable);
        var monitors = (known.Result ?? []).Where(row => row.ScreeningSource == SourceKey && row.State == KycMonitorState.ACTIVE
            && row.ErasedAt is null && !string.IsNullOrWhiteSpace(row.LineageKey)).ToList();
        if (monitors.Count == 0) return AZOAResult<bool>.Success(false);

        var now = _clock.GetUtcNow();
        var missed = false;
        var contradicted = false;
        foreach (var monitor in monitors)
        {
            var read = fetch ? await ReadMonitoredReportAsync(canonical, sessionId, monitor, ct)
                : evidence is null ? null : Interpret(evidence.ScreeningsJson);
            if (read is null)
            {
                // Persisted miss marker: last_polled_at newer than last_follow_up_at. The second consecutive miss
                // closes the gate (MANUAL_REVIEW, provider_decision UNREADABLE) instead of retrying forever.
                if (monitor.LastPolledAt is { } failedAt && (monitor.LastFollowUpAt is null || monitor.LastFollowUpAt < failedAt))
                {
                    var unreadable = await ApplyVendorVerdictAsync(monitor, canonical, KycScreeningDecision.MANUAL_REVIEW, UnreadableVerdict,
                        Assessment.Empty, now, ct);
                    if (unreadable.IsError) return unreadable;
                    await store.RecordMonitorFollowUpAsync(monitor.Id, null, now, ct);
                    if (!fetch) missed = true;
                    continue;
                }
                await store.TouchMonitorPolledAsync(monitor.Id, now, ct);
                missed = true;
                continue;
            }

            var (assessment, lastScreenedAt) = read.Value;
            var applied = await ApplyVendorVerdictAsync(monitor, canonical, assessment.Decision, assessment.Decision.ToString(), assessment, now, ct);
            if (applied.IsError) return applied;
            await store.RecordMonitorFollowUpAsync(monitor.Id, lastScreenedAt, now, ct);
            // Invariant, not trust in the write: adverse evidence that does not leave the lineage adverse (dedupe over an
            // operator Clear, say) is reported as not applied, so recovery suspends instead of accepting "None".
            if (assessment.Decision != KycScreeningDecision.NO_HIT && await LineageIsClearAsync(monitor, ct) is not false) contradicted = true;
        }
        return missed ? AZOAResult<bool>.Failure("The Didit AML report could not be re-read.") : AZOAResult<bool>.Success(fetch || !contradicted);
    }

    // Null when unreadable (treated as not proven clear by callers).
    private async Task<bool?> LineageIsClearAsync(KycScreeningMonitor monitor, CancellationToken ct)
    {
        if (!Guid.TryParseExact(monitor.SubjectUserId ?? string.Empty, "N", out var userId)) return null;
        Guid? tenantId = Guid.TryParseExact(monitor.TenantId ?? string.Empty, "N", out var tenant) ? tenant : null;
        var read = await KycAmlStreams.ReadAsync(store, userId, tenantId, monitor.LineageKey!, ct);
        return read.IsError ? null : read.Result.Effective == KycScreeningDecision.NO_HIT;
    }

    /// <summary>Re-reads one monitored report through the decision endpoint; null when it cannot be read or verified.</summary>
    private async Task<(Assessment, string?)?> ReadMonitoredReportAsync(string canonical, Guid sessionId, KycScreeningMonitor monitor, CancellationToken ct)
    {
        if (!didit.GetHostedCapabilities().Available) return null;
        // A saved standalone screening is a Didit session too: request_id works with GET /v3/session/{id}/decision/.
        var response = await didit.SendAsync(HttpMethod.Get, $"/v3/session/{canonical}/decision/", null, null, ct);
        if (response.IsError || response.Result is null || response.Result.Status != HttpStatusCode.OK) return null;
        try
        {
            using var document = HostedIdentityProtocol.Parse(response.Result.Body, DiditKycProviderService.MaxPayloadBytes);
            var root = document.RootElement;
            if (!Guid.TryParse(HostedIdentityProtocol.Text(root, "session_id"), out var echoed) || echoed != sessionId || !didit.EnvironmentMatches(root))
                return null;
            // A standalone screening was created with vendor_data = its lineage key; anything else is not this lineage's report.
            if (monitor.ReferenceKind == StandaloneReference && HostedIdentityProtocol.Text(root, "vendor_data") != monitor.LineageKey)
                return null;
            return Interpret(root.TryGetProperty("aml_screenings", out var array) && array.ValueKind == JsonValueKind.Array ? array.GetRawText() : null);
        }
        catch (JsonException) { return null; }
    }

    // Present-but-unfinished (or absent) AML after approval never reads clear.
    private static (Assessment, string?)? Interpret(string? screenings)
    {
        var assessment = AssessJson(screenings, requireMonitoring: false);
        if (assessment.Error is not null) assessment = Assessment.Empty with { Decision = KycScreeningDecision.MANUAL_REVIEW };
        return (assessment, LastScreenedAt(screenings));
    }

    /// <summary>Appends a vendor-stream row only when the vendor's own verdict changed; precedence is applied by readers.</summary>
    private async Task<AZOAResult<bool>> ApplyVendorVerdictAsync(KycScreeningMonitor monitor, string reference, KycScreeningDecision vendor,
        string vendorVerdict, Assessment assessment, DateTimeOffset now, CancellationToken ct)
    {
        if (!Guid.TryParseExact(monitor.SubjectUserId ?? string.Empty, "N", out var userId))
            return AZOAResult<bool>.Failure("The monitored lineage names no subject; its evidence cannot be applied.");
        Guid? tenantId = Guid.TryParseExact(monitor.TenantId ?? string.Empty, "N", out var tenant) ? tenant : null;
        var history = await store.GetLineageResultsAsync(userId, tenantId, monitor.LineageKey!, ct);
        if (history.IsError) return AZOAResult<bool>.FailureWithCode(history.Message, AzoaErrorCodes.DependencyUnavailable);
        var lineage = KycAmlStreams.Ordered((history.Result ?? []).Where(row => row.LineageKey == monitor.LineageKey)).Reverse().ToList();
        var lastVendor = lineage.FirstOrDefault(row => row.ScreeningSource == SourceKey && !KycAmlStreams.IsOperatorVerdict(row));
        // Repeated and unrelated callbacks carry the same vendor verdict: nothing to write.
        if (lastVendor is not null && string.Equals(lastVendor.ProviderDecision ?? lastVendor.Decision.ToString(), vendorVerdict, StringComparison.Ordinal)
            && lastVendor.HitCount == assessment.HitCount && lastVendor.TopScore == assessment.TopScore)
            return AZOAResult<bool>.Success(true);
        // The vendor stream stores the vendor's verdict as-is; KycAmlStreams.Effective decides what it means after an operator verdict.
        var row = NewResult(vendor, assessment, reference, monitor.LineageKey!, monitor.SubjectUserId, monitor.TenantId, monitor.QueryFullName,
            string.IsNullOrEmpty(monitor.QueryBirthdayTimeFrom) ? null : monitor.QueryBirthdayTimeFrom, monitor.Id, now);
        row.ProviderDecision = vendorVerdict;
        // Belt and braces for any timestamp consumer; ordering itself is the store-assigned sequence.
        if (lineage.FirstOrDefault() is { } latest && row.ScreenedAt <= latest.ScreenedAt) row.ScreenedAt = latest.ScreenedAt.AddTicks(1);
        var saved = await store.SaveResultAsync(row, ct);
        return saved.IsError ? AZOAResult<bool>.FailureWithCode(saved.Message, AzoaErrorCodes.DependencyUnavailable) : AZOAResult<bool>.Success(true);
    }

    private async Task<AZOAResult<(Assessment, string)?>> ScreenStandaloneAsync(KycScreeningRequest request, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["full_name"] = request.FullName.Trim(),
            ["entity_type"] = "person",
            ["date_of_birth"] = Birthday(request.Subject.Birthday),
            ["nationality"] = request.Subject.Citizenship is { Length: 2 } citizenship && citizenship.All(char.IsAsciiLetter)
                ? citizenship.ToUpperInvariant() : null,
            ["document_number"] = string.IsNullOrWhiteSpace(request.Subject.DocumentNumber) ? null : request.Subject.DocumentNumber.Trim(),
            ["include_adverse_media"] = false,
            // Ongoing monitoring requires a saved screening (Didit returns 400 otherwise), so it is persisted at Didit.
            ["include_ongoing_monitoring"] = true,
            ["save_api_request"] = true,
            ["vendor_data"] = request.LineageKey,
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
        // The lineage key makes a retried screening return the first response instead of billing a second one.
        var response = await didit.SendAsync(HttpMethod.Post, "/v3/aml/", JsonSerializer.Serialize(body), request.LineageKey, ct);
        if (response.IsError || response.Result is null)
            return AZOAResult<(Assessment, string)?>.FailureWithCode(response.Message, AzoaErrorCodes.DependencyUnavailable);
        if (response.Result.Status != HttpStatusCode.OK)
            return AZOAResult<(Assessment, string)?>.FailureWithCode("The Didit AML screening was refused.", AzoaErrorCodes.DependencyUnavailable);
        Guid requestId;
        try
        {
            using var document = HostedIdentityProtocol.Parse(response.Result.Body, DiditKycProviderService.MaxPayloadBytes);
            var root = document.RootElement;
            if (!Guid.TryParse(HostedIdentityProtocol.Text(root, "request_id"), out requestId)
                || HostedIdentityProtocol.Text(root, "vendor_data") != request.LineageKey
                || !root.TryGetProperty("aml", out var aml) || aml.ValueKind != JsonValueKind.Object)
                return AZOAResult<(Assessment, string)?>.Failure("The Didit AML screening response did not satisfy the documented shape.");
        }
        catch (JsonException)
        {
            return AZOAResult<(Assessment, string)?>.Failure("The Didit AML screening response was unreadable.");
        }

        // The standalone response does not document the monitoring flag; the saved screening's report does. Read it back.
        var reference = requestId.ToString("D");
        var saved = await didit.SendAsync(HttpMethod.Get, $"/v3/session/{reference}/decision/", null, null, ct);
        if (saved.IsError || saved.Result is null || saved.Result.Status != HttpStatusCode.OK)
            return AZOAResult<(Assessment, string)?>.FailureWithCode("The saved Didit AML screening could not be read back.", AzoaErrorCodes.DependencyUnavailable);
        try
        {
            using var document = HostedIdentityProtocol.Parse(saved.Result.Body, DiditKycProviderService.MaxPayloadBytes);
            var root = document.RootElement;
            if (!Guid.TryParse(HostedIdentityProtocol.Text(root, "session_id"), out var echoed) || echoed != requestId
                || !didit.EnvironmentMatches(root) || HostedIdentityProtocol.Text(root, "vendor_data") != request.LineageKey)
                return AZOAResult<(Assessment, string)?>.Failure("The saved Didit AML screening did not match this request.");
            var screenings = root.TryGetProperty("aml_screenings", out var array) && array.ValueKind == JsonValueKind.Array ? array.GetRawText() : null;
            return AZOAResult<(Assessment, string)?>.Success((AssessJson(screenings), reference));
        }
        catch (JsonException)
        {
            return AZOAResult<(Assessment, string)?>.Failure("The saved Didit AML screening was unreadable.");
        }
    }

    /// <summary>Classifies Didit AML reports by their documented <c>status</c>; the worst report wins.</summary>
    internal static Assessment AssessJson(string? screeningsJson, bool requireMonitoring = true)
    {
        if (string.IsNullOrWhiteSpace(screeningsJson))
            return Assessment.Fail("The approved verification carried no AML screening.", KycScreeningErrorCodes.EvidenceMissing);
        using var document = JsonDocument.Parse(screeningsJson);
        var entries = document.RootElement;
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
            return Assessment.Fail("The approved verification carried no AML screening.", KycScreeningErrorCodes.EvidenceMissing);
        var decision = KycScreeningDecision.NO_HIT;
        var topScore = 0;
        var hitCount = 0;
        var topics = new SortedSet<string>(StringComparer.Ordinal);
        var people = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries.EnumerateArray())
        {
            var verdict = HostedIdentityProtocol.Text(entry, "status") switch
            {
                "Approved" => KycScreeningDecision.NO_HIT,
                "In Review" => KycScreeningDecision.MANUAL_REVIEW,
                "Declined" => KycScreeningDecision.HIT,
                _ => (KycScreeningDecision?)null,
            };
            if (verdict is null)
                return Assessment.Fail("The AML screening has not finished.", KycScreeningErrorCodes.EvidenceMissing);
            // Absent is not enabled: an approval needs every report under ongoing monitoring.
            if (requireMonitoring && !(entry.TryGetProperty("is_ongoing_monitoring_enabled", out var monitored) && monitored.ValueKind == JsonValueKind.True))
                return Assessment.Fail("Ongoing AML monitoring is not enabled for this screening.", KycScreeningErrorCodes.MonitoringUnavailable);
            decision = Worse(decision, verdict.Value);
            if (entry.TryGetProperty("score", out var score) && score.ValueKind == JsonValueKind.Number)
                topScore = Math.Max(topScore, (int)Math.Round(score.GetDouble(), MidpointRounding.AwayFromZero));
            if (entry.TryGetProperty("total_hits", out var total) && total.TryGetInt32(out var hits)) hitCount += Math.Max(hits, 0);
            if (entry.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array)
                foreach (var warning in warnings.EnumerateArray())
                    if (HostedIdentityProtocol.Text(warning, "risk") is { } risk && HostedIdentityProtocol.SafeToken(risk, 64)) topics.Add(risk);
            if (entry.TryGetProperty("hits", out var hitList) && hitList.ValueKind == JsonValueKind.Array)
                foreach (var hit in hitList.EnumerateArray())
                    if (HostedIdentityProtocol.Text(hit, "id") is { } id && HostedIdentityProtocol.SafeToken(id, 64)) people.Add(id);
        }
        return new Assessment(decision, topScore, hitCount, topics.ToList(), people.ToList(), null, null);
    }

    private KycScreeningResult NewResult(KycScreeningDecision decision, Assessment assessment, string reference, string lineageKey,
        string? subjectUserId, string? tenantId, string? fullName, string? birthday, string? monitorId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        LineageKey = lineageKey,
        ScreeningSource = SourceKey,
        ProviderReference = reference,
        ProviderDecision = assessment.Decision.ToString(),
        SubjectUserId = subjectUserId,
        TenantId = tenantId,
        QueryFullName = fullName,
        QueryBirthdayTimeFrom = birthday,
        ScoreThreshold = 0,
        Decision = decision,
        TopScore = assessment.TopScore,
        HitCount = assessment.HitCount,
        Topics = assessment.Topics,
        PersonIds = assessment.PersonIds,
        MonitorId = monitorId,
        PolicyVersion = PolicyVersion,
        ResultsTruncated = false,
        RetentionExpiresAt = now.AddDays(RetentionDays),
        ScreenedAt = now,
        CreatedDate = now,
        ModifiedDate = now,
    };

    private static KycScreeningDecision Worse(KycScreeningDecision left, KycScreeningDecision right)
        => left == KycScreeningDecision.HIT || right == KycScreeningDecision.HIT ? KycScreeningDecision.HIT
            : left == KycScreeningDecision.MANUAL_REVIEW || right == KycScreeningDecision.MANUAL_REVIEW ? KycScreeningDecision.MANUAL_REVIEW
            : KycScreeningDecision.NO_HIT;

    private static string? Birthday(string? value)
        => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? value : null;

    private static string? LastScreenedAt(string? screeningsJson)
    {
        if (screeningsJson is null) return null;
        using var document = JsonDocument.Parse(screeningsJson);
        return document.RootElement.ValueKind != JsonValueKind.Array ? null : document.RootElement.EnumerateArray()
            .Select(entry => HostedIdentityProtocol.Text(entry, "last_ongoing_screening_at"))
            .Where(value => HostedIdentityProtocol.SafeToken(value, 64)).Max(StringComparer.Ordinal);
    }

    internal sealed record Assessment(KycScreeningDecision Decision, int TopScore, int HitCount, IReadOnlyList<string> Topics,
        IReadOnlyList<string> PersonIds, string? Error, string? Code)
    {
        public static readonly Assessment Empty = new(KycScreeningDecision.MANUAL_REVIEW, 0, 0, [], [], null, null);
        public static Assessment Fail(string error, string code) => Empty with { Error = error, Code = code };
    }
}
