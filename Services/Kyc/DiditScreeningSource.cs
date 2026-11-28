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
/// Didit AML: the in-session <c>aml_screenings[]</c> for a Didit approval, the standalone <c>POST /v3/aml/</c>
/// for any other provider. Verdicts come from Didit's documented status field. See Services/Kyc/AGENTS.md §didit-aml.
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
            assessment = AssessJson(evidence.ScreeningsJson, requireMonitoring: true);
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
        return await store.SaveResultAsync(NewResult(assessment, reference, request.LineageKey,
            request.SubjectUserId == Guid.Empty ? null : request.SubjectUserId.ToString("N"),
            request.TenantId is null || request.TenantId == Guid.Empty ? null : request.TenantId.Value.ToString("N"),
            request.FullName.Trim(), Birthday(request.Subject.Birthday), null, now), ct);
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<KycScreeningMonitor>> RegisterMonitorAsync(
        KycScreeningRequest request, KycScreeningResult screened, CancellationToken ct = default)
    {
        // Didit monitors the screened session itself; the local row lets its callbacks find this lineage.
        if (string.IsNullOrWhiteSpace(screened.ProviderReference) || screened.ScreeningSource != SourceKey)
            return AZOAResult<KycScreeningMonitor>.FailureWithCode("The Didit screening carried no monitorable reference.",
                KycScreeningErrorCodes.MonitoringUnavailable);
        var now = _clock.GetUtcNow();
        return await store.SaveMonitorAsync(new KycScreeningMonitor
        {
            Id = Guid.NewGuid().ToString("N"),
            ProviderMonitorId = screened.ProviderReference,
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
    public async Task<AZOAResult<bool>> RefreshAsync(string providerReference, CancellationToken ct = default)
    {
        if (!Guid.TryParse(providerReference, out var sessionId)) return AZOAResult<bool>.Success(false);
        var canonical = sessionId.ToString("D");
        var known = await store.GetMonitorsByProviderIdAsync(canonical, ct);
        if (known.IsError) return AZOAResult<bool>.FailureWithCode(known.Message, AzoaErrorCodes.DependencyUnavailable);
        var monitors = (known.Result ?? []).Where(row => row.ScreeningSource == SourceKey && row.State == KycMonitorState.ACTIVE
            && row.ErasedAt is null && !string.IsNullOrWhiteSpace(row.LineageKey)).ToList();
        if (monitors.Count == 0) return AZOAResult<bool>.Success(false);
        if (!didit.GetHostedCapabilities().Available) return AZOAResult<bool>.Failure("The Didit screening source is not fully configured.");

        var response = await didit.SendAsync(HttpMethod.Get, $"/v3/session/{canonical}/decision/", null, null, ct);
        if (response.IsError || response.Result is null || response.Result.Status != HttpStatusCode.OK)
            return AZOAResult<bool>.Failure("The Didit AML report could not be re-read.");
        Assessment assessment;
        string? lastScreenedAt;
        try
        {
            using var document = HostedIdentityProtocol.Parse(response.Result.Body, DiditKycProviderService.MaxPayloadBytes);
            var root = document.RootElement;
            if (!Guid.TryParse(HostedIdentityProtocol.Text(root, "session_id"), out var echoed) || echoed != sessionId || !didit.EnvironmentMatches(root))
                return AZOAResult<bool>.Failure("The Didit AML report did not match the monitored session.");
            var screenings = root.TryGetProperty("aml_screenings", out var array) && array.ValueKind == JsonValueKind.Array ? array.GetRawText() : null;
            assessment = AssessJson(screenings, requireMonitoring: false);
            // A post-approval change that leaves no readable verdict closes the gate; it never keeps a clear one.
            if (assessment.Error is not null) assessment = Assessment.Review(assessment);
            assessment = HostedIdentityProtocol.Text(root, "status") switch
            {
                "Declined" => assessment with { Decision = KycScreeningDecision.HIT },
                "Approved" => assessment,
                _ => assessment.Decision == KycScreeningDecision.NO_HIT ? assessment with { Decision = KycScreeningDecision.MANUAL_REVIEW } : assessment,
            };
            lastScreenedAt = LastScreenedAt(screenings);
        }
        catch (JsonException) { return AZOAResult<bool>.Failure("The Didit AML report was unreadable."); }

        var now = _clock.GetUtcNow();
        foreach (var monitor in monitors)
        {
            if (!Guid.TryParseExact(monitor.SubjectUserId ?? string.Empty, "N", out var userId)) continue;
            Guid? tenantId = Guid.TryParseExact(monitor.TenantId ?? string.Empty, "N", out var tenant) ? tenant : null;
            var latest = await store.GetLatestResultAsync(userId, tenantId, ct, monitor.LineageKey);
            if (latest.IsError) return AZOAResult<bool>.FailureWithCode(latest.Message, AzoaErrorCodes.DependencyUnavailable);
            // Callbacks repeat and arrive out of order; only a changed verdict writes a row.
            if (latest.Result is { } current && current.Decision == assessment.Decision && current.HitCount == assessment.HitCount
                && current.TopScore == assessment.TopScore && !current.ResultsTruncated) continue;
            var saved = await store.SaveResultAsync(NewResult(assessment, canonical, monitor.LineageKey!, monitor.SubjectUserId, monitor.TenantId,
                monitor.QueryFullName, string.IsNullOrEmpty(monitor.QueryBirthdayTimeFrom) ? null : monitor.QueryBirthdayTimeFrom, monitor.Id, now), ct);
            if (saved.IsError) return AZOAResult<bool>.FailureWithCode(saved.Message, AzoaErrorCodes.DependencyUnavailable);
            await store.RecordMonitorFollowUpAsync(monitor.Id, lastScreenedAt, now, ct);
        }
        return AZOAResult<bool>.Success(true);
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
            ["include_ongoing_monitoring"] = true,
            ["save_api_request"] = true,
            ["vendor_data"] = request.Session.Id,
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value);
        // The lineage key makes a retried screening return the first response instead of billing a second one.
        var response = await didit.SendAsync(HttpMethod.Post, "/v3/aml/", JsonSerializer.Serialize(body), request.LineageKey, ct);
        if (response.IsError || response.Result is null)
            return AZOAResult<(Assessment, string)?>.FailureWithCode(response.Message, AzoaErrorCodes.DependencyUnavailable);
        if (response.Result.Status != HttpStatusCode.OK)
            return AZOAResult<(Assessment, string)?>.FailureWithCode("The Didit AML screening was refused.", AzoaErrorCodes.DependencyUnavailable);
        try
        {
            using var document = HostedIdentityProtocol.Parse(response.Result.Body, DiditKycProviderService.MaxPayloadBytes);
            var root = document.RootElement;
            if (!Guid.TryParse(HostedIdentityProtocol.Text(root, "request_id"), out var requestId)
                || HostedIdentityProtocol.Text(root, "vendor_data") != request.Session.Id
                || !root.TryGetProperty("aml", out var aml) || aml.ValueKind != JsonValueKind.Object)
                return AZOAResult<(Assessment, string)?>.Failure("The Didit AML screening response did not satisfy the documented shape.");
            return AZOAResult<(Assessment, string)?>.Success((AssessJson("[" + aml.GetRawText() + "]", requireMonitoring: false), requestId.ToString("D")));
        }
        catch (JsonException)
        {
            return AZOAResult<(Assessment, string)?>.Failure("The Didit AML screening response was unreadable.");
        }
    }

    /// <summary>Classifies Didit AML reports by their documented <c>status</c>; the worst report wins.</summary>
    internal static Assessment AssessJson(string? screeningsJson, bool requireMonitoring)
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
            var status = HostedIdentityProtocol.Text(entry, "status");
            var verdict = status switch
            {
                "Approved" => KycScreeningDecision.NO_HIT,
                "In Review" => KycScreeningDecision.MANUAL_REVIEW,
                "Declined" => KycScreeningDecision.HIT,
                _ => (KycScreeningDecision?)null,
            };
            if (verdict is null)
                return Assessment.Fail("The AML screening has not finished.", KycScreeningErrorCodes.EvidenceMissing);
            if (requireMonitoring && !(entry.TryGetProperty("is_ongoing_monitoring_enabled", out var monitored) && monitored.ValueKind == JsonValueKind.True))
                return Assessment.Fail("Ongoing AML monitoring is not enabled for this screening.", KycScreeningErrorCodes.MonitoringUnavailable);
            if (!requireMonitoring && entry.TryGetProperty("is_ongoing_monitoring_enabled", out var flag) && flag.ValueKind == JsonValueKind.False)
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

    private KycScreeningResult NewResult(Assessment assessment, string reference, string lineageKey, string? subjectUserId, string? tenantId,
        string? fullName, string? birthday, string? monitorId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        LineageKey = lineageKey,
        ScreeningSource = SourceKey,
        ProviderReference = reference,
        SubjectUserId = subjectUserId,
        TenantId = tenantId,
        QueryFullName = fullName,
        QueryBirthdayTimeFrom = birthday,
        ScoreThreshold = 0,
        Decision = assessment.Decision,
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
        return document.RootElement.EnumerateArray()
            .Select(entry => HostedIdentityProtocol.Text(entry, "last_ongoing_screening_at"))
            .Where(value => HostedIdentityProtocol.SafeToken(value, 64)).Max(StringComparer.Ordinal);
    }

    internal sealed record Assessment(KycScreeningDecision Decision, int TopScore, int HitCount, IReadOnlyList<string> Topics,
        IReadOnlyList<string> PersonIds, string? Error, string? Code)
    {
        public static Assessment Fail(string error, string code) => new(KycScreeningDecision.MANUAL_REVIEW, 0, 0, [], [], error, code);
        public static Assessment Review(Assessment failed) => failed with { Decision = KycScreeningDecision.MANUAL_REVIEW, Error = null, Code = null };
    }
}
