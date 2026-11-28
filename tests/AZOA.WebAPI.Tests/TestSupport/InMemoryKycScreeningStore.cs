// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Kyc;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Kyc;

namespace AZOA.WebAPI.Tests.TestSupport;

/// <summary>
/// In-memory <see cref="IKycScreeningStore"/> that reproduces the SurrealDB store's
/// TENANT SCOPING. Every lookup filters on the tenant exactly the way the real
/// predicates do, so a test that would pass against a scopeless fake fails here —
/// which is the whole point, given the cross-tenant leak this store was hardened for.
/// </summary>
public sealed class InMemoryKycScreeningStore : IKycScreeningStore
{
    private readonly List<KycScreeningResult> _results = [];
    private readonly List<KycScreeningMonitor> _monitors = [];

    public IReadOnlyList<KycScreeningResult> SavedResults => _results;
    public IReadOnlyList<KycScreeningMonitor> SavedMonitors => _monitors;

    public KycScreeningPollState? PollState { get; set; }
    public int PollSuccessCount { get; private set; }
    public int PollFailureCount { get; private set; }

    /// <summary>Forces every read to fail, for fail-closed-on-store-error coverage.</summary>
    public bool FailReads { get; set; }

    /// <summary>Fails only the provider-id lookup, which the poll must not treat as "not ours".</summary>
    public bool FailMonitorLookup { get; set; }

    public KycScreeningResult SeedResult(
        Guid userId,
        Guid? tenantId,
        KycScreeningDecision decision,
        DateTimeOffset? screenedAt = null,
        bool resultsTruncated = false, string? lineageKey = null)
    {
        var result = new KycScreeningResult
        {
            Id = Guid.NewGuid().ToString("N"),
            LineageKey = lineageKey,
            SubjectUserId = userId.ToString("N"),
            TenantId = tenantId is null || tenantId == Guid.Empty ? null : tenantId.Value.ToString("N"),
            QueryFullName = "Ada Lovelace",
            QueryBirthdayTimeFrom = "1815-12-10",
            Decision = decision,
            ResultsTruncated = resultsTruncated,
            PolicyVersion = KycScreeningRiskPolicy.CurrentPolicyVersion,
            ScreenedAt = screenedAt ?? DateTimeOffset.UtcNow,
            CreatedDate = screenedAt ?? DateTimeOffset.UtcNow,
        };
        // Seeded history is sequenced like migrated rows: from its screened-at instant (ticks stand in for nanoseconds).
        result.Sequence = result.ScreenedAt.UtcTicks;
        _results.Add(result);
        return result;
    }

    public KycScreeningMonitor SeedMonitor(
        string fullName,
        string birthday,
        string providerMonitorId,
        Guid? tenantId = null,
        Guid? subjectUserId = null,
        string? lastObserved = null,
        DateTimeOffset? retentionExpiresAt = null, string? lineageKey = null)
    {
        var monitor = new KycScreeningMonitor
        {
            Id = Guid.NewGuid().ToString("N"),
            LineageKey = lineageKey,
            ProviderMonitorId = providerMonitorId,
            TenantScope = KycPersonKeyDeriver.ScopeValue(tenantId),
            TenantId = tenantId is null || tenantId == Guid.Empty ? null : tenantId.Value.ToString("N"),
            SubjectUserId = subjectUserId?.ToString("N"),
            QueryFullName = fullName,
            QueryBirthdayTimeFrom = birthday,
            FollowUpScoreThreshold = 80,
            State = KycMonitorState.ACTIVE,
            LastObservedUpdateDate = lastObserved,
            RetentionExpiresAt = retentionExpiresAt,
        };
        _monitors.Add(monitor);
        return monitor;
    }

    public Task<AZOAResult<KycScreeningResult>> SaveResultIfLineageHeadAsync(
        KycScreeningResult result, long expectedLineageHead, CancellationToken ct = default)
    {
        var racing = BeforeNextSave;
        BeforeNextSave = null;
        racing?.Invoke();
        var head = _results.Where(item => item.LineageKey == result.LineageKey && item.SubjectUserId == result.SubjectUserId
                && item.TenantId == result.TenantId).Select(item => item.Sequence ?? 0).DefaultIfEmpty(-1).Max();
        var unsequenced = _results.Any(item => item.LineageKey == result.LineageKey && item.SubjectUserId == result.SubjectUserId
            && item.TenantId == result.TenantId && item.Sequence is null && item.Id != result.Id);
        return head == expectedLineageHead && !unsequenced
            ? SaveResultAsync(result, ct)
            : Task.FromResult(AZOAResult<KycScreeningResult>.FailureWithCode("lineage changed", KycScreeningErrorCodes.LineageChanged));
    }

    /// <summary>Hook run just before the next save is applied (tests inject a racing write here).</summary>
    public Action? BeforeNextSave { get; set; }

    public Task<AZOAResult<KycScreeningResult>> SaveResultAsync(
        KycScreeningResult result, CancellationToken ct = default)
    {
        // Mirrors the store: per-lineage max + 1, independent of any writer's clock.
        if (!string.IsNullOrWhiteSpace(result.LineageKey))
            result.Sequence = _results.Where(item => item.LineageKey == result.LineageKey)
                .Select(item => item.Sequence ?? 0).DefaultIfEmpty(0).Max() + 1;
        _results.Add(result);
        return Task.FromResult(AZOAResult<KycScreeningResult>.Success(result));
    }

    /// <summary>Test helper (no longer a store method): newest row by screened_at, for legacy fixture assertions only.</summary>
    public Task<AZOAResult<KycScreeningResult>> GetLatestResultAsync(
        Guid userId, Guid? tenantId, CancellationToken ct = default, string? lineageKey = null)
    {
        if (FailReads)
            return Task.FromResult(AZOAResult<KycScreeningResult>.Failure("store unavailable"));

        var row = MatchingResults(userId, tenantId)
            .Where(item => lineageKey == null || item.LineageKey == lineageKey)
            .OrderByDescending(item => item.ScreenedAt)
            .FirstOrDefault();
        return Task.FromResult(new AZOAResult<KycScreeningResult> { Result = row });
    }

    public Task<AZOAResult<IReadOnlyList<KycScreeningResult>>> GetLineageResultsAsync(
        Guid userId, Guid? tenantId, string lineageKey, CancellationToken ct = default)
    {
        if (FailReads)
            return Task.FromResult(AZOAResult<IReadOnlyList<KycScreeningResult>>.Failure("store unavailable"));

        var rows = MatchingResults(userId, tenantId).Where(item => item.LineageKey == lineageKey).ToList();
        if (rows.Count >= KycAmlStreams.LineageReadLimit)
            return Task.FromResult(AZOAResult<IReadOnlyList<KycScreeningResult>>.FailureWithCode("lineage too long",
                KycScreeningErrorCodes.LineageTooLong));
        return Task.FromResult(AZOAResult<IReadOnlyList<KycScreeningResult>>.Success(KycAmlStreams.Ordered(rows)));
    }

    public Task<AZOAResult<IReadOnlyList<KycScreeningResult>>> GetResultsForUserAsync(
        Guid userId, Guid? tenantId, int limit, CancellationToken ct = default)
    {
        if (FailReads)
            return Task.FromResult(AZOAResult<IReadOnlyList<KycScreeningResult>>.Failure("store unavailable"));

        return Task.FromResult(AZOAResult<IReadOnlyList<KycScreeningResult>>.Success(
            MatchingResults(userId, tenantId)
                .OrderByDescending(item => item.ScreenedAt)
                .Take(limit)
                .ToList()));
    }

    public Task<AZOAResult<KycScreeningMonitor>> SaveMonitorAsync(
        KycScreeningMonitor monitor, CancellationToken ct = default)
    {
        _monitors.Add(monitor);
        return Task.FromResult(AZOAResult<KycScreeningMonitor>.Success(monitor));
    }

    public Task<AZOAResult<KycScreeningMonitor>> GetMonitorByQueryAsync(
        string tenantScope,
        string? queryFullName,
        string? queryBirthdayTimeFrom,
        CancellationToken ct = default, string? lineageKey = null)
    {
        if (FailReads)
            return Task.FromResult(AZOAResult<KycScreeningMonitor>.Failure("store unavailable"));

        var row = _monitors.FirstOrDefault(monitor =>
            monitor.TenantScope == tenantScope
            && monitor.LineageKey == lineageKey
            && monitor.QueryFullName == queryFullName
            && (monitor.QueryBirthdayTimeFrom ?? string.Empty) == (queryBirthdayTimeFrom ?? string.Empty));
        return Task.FromResult(new AZOAResult<KycScreeningMonitor> { Result = row });
    }

    public Task<AZOAResult<string>> GetProviderMonitorIdByQueryAsync(
        string? queryFullName,
        string? queryBirthdayTimeFrom,
        CancellationToken ct = default)
    {
        if (FailReads)
            return Task.FromResult(AZOAResult<string>.Failure("store unavailable"));

        var id = _monitors
            .Where(monitor => monitor.QueryFullName == queryFullName
                && (monitor.QueryBirthdayTimeFrom ?? string.Empty) == (queryBirthdayTimeFrom ?? string.Empty)
                && monitor.State == KycMonitorState.ACTIVE)
            .Select(monitor => monitor.ProviderMonitorId)
            .FirstOrDefault();
        return Task.FromResult(new AZOAResult<string> { Result = id });
    }

    public Task<AZOAResult<IReadOnlyList<KycScreeningMonitor>>> GetMonitorsByProviderIdAsync(
        string providerMonitorId, CancellationToken ct = default)
    {
        if (FailReads || FailMonitorLookup)
        {
            return Task.FromResult(
                AZOAResult<IReadOnlyList<KycScreeningMonitor>>.Failure("store unavailable"));
        }

        return Task.FromResult(AZOAResult<IReadOnlyList<KycScreeningMonitor>>.Success(
            _monitors.Where(monitor => monitor.ProviderMonitorId == providerMonitorId).ToList()));
    }

    public Task<AZOAResult<bool>> MarkMonitorRemovedAsync(
        string tenantScope,
        string providerMonitorId,
        DateTimeOffset removedAt,
        CancellationToken ct = default)
    {
        foreach (var monitor in _monitors.Where(item =>
                     item.TenantScope == tenantScope && item.ProviderMonitorId == providerMonitorId))
        {
            monitor.State = KycMonitorState.REMOVED;
            monitor.RemovedAt = removedAt;
        }

        return Task.FromResult(AZOAResult<bool>.Success(true));
    }

    public Task<AZOAResult<bool>> TouchMonitorPolledAsync(
        string monitorId, DateTimeOffset polledAt, CancellationToken ct = default)
    {
        var monitor = _monitors.FirstOrDefault(item => item.Id == monitorId);
        if (monitor is not null)
            monitor.LastPolledAt = polledAt;
        return Task.FromResult(AZOAResult<bool>.Success(true));
    }

    public Task<AZOAResult<bool>> RecordMonitorFollowUpAsync(
        string monitorId,
        string? observedUpdateDate,
        DateTimeOffset followedUpAt,
        CancellationToken ct = default)
    {
        var monitor = _monitors.FirstOrDefault(item => item.Id == monitorId);
        if (monitor is not null)
        {
            monitor.LastObservedUpdateDate = observedUpdateDate;
            monitor.LastFollowUpAt = followedUpAt;
        }

        return Task.FromResult(AZOAResult<bool>.Success(true));
    }

    public Task<AZOAResult<int>> EraseSubjectAsync(
        IReadOnlyList<string> userIds,
        Guid? tenantId,
        string reason,
        DateTimeOffset erasedAt,
        CancellationToken ct = default)
    {
        var tenantKey = tenantId is null || tenantId == Guid.Empty ? null : tenantId.Value.ToString("N");
        var erased = 0;

        foreach (var result in _results.Where(item =>
                     item.SubjectUserId is not null
                     && userIds.Contains(item.SubjectUserId, StringComparer.Ordinal)
                     && item.TenantId == tenantKey
                     && item.ErasedAt is null))
        {
            Tombstone(result, reason, erasedAt);
            erased++;
        }

        foreach (var monitor in _monitors.Where(item =>
                     item.SubjectUserId is not null
                     && userIds.Contains(item.SubjectUserId, StringComparer.Ordinal)
                     && item.TenantId == tenantKey
                     && item.ErasedAt is null))
        {
            Tombstone(monitor, reason, erasedAt);
            erased++;
        }

        return Task.FromResult(AZOAResult<int>.Success(erased));
    }

    public Task<AZOAResult<int>> EraseRetentionExpiredAsync(
        DateTimeOffset asOf,
        string reason,
        int limit,
        CancellationToken ct = default)
    {
        var erased = 0;

        foreach (var result in _results
                     .Where(item => item.ErasedAt is null
                         && item.RetentionExpiresAt is not null
                         && item.RetentionExpiresAt <= asOf)
                     .Take(limit)
                     .ToList())
        {
            Tombstone(result, reason, asOf);
            erased++;
        }

        foreach (var monitor in _monitors
                     .Where(item => item.ErasedAt is null
                         && item.RetentionExpiresAt is not null
                         && item.RetentionExpiresAt <= asOf)
                     .Take(limit)
                     .ToList())
        {
            Tombstone(monitor, reason, asOf);
            erased++;
        }

        return Task.FromResult(AZOAResult<int>.Success(erased));
    }

    public Task<AZOAResult<KycScreeningPollState>> GetPollStateAsync(CancellationToken ct = default)
        => Task.FromResult(new AZOAResult<KycScreeningPollState> { Result = PollState });

    public Task<AZOAResult<bool>> RecordPollSuccessAsync(
        string? highWaterMarkDate,
        DateTimeOffset completedAt,
        int changedCount,
        CancellationToken ct = default)
    {
        PollSuccessCount++;
        return Task.FromResult(AZOAResult<bool>.Success(true));
    }

    public Task<AZOAResult<bool>> RecordPollFailureAsync(
        DateTimeOffset failedAt, CancellationToken ct = default)
    {
        PollFailureCount++;
        return Task.FromResult(AZOAResult<bool>.Success(true));
    }

    private IEnumerable<KycScreeningResult> MatchingResults(Guid userId, Guid? tenantId)
    {
        var userKey = userId.ToString("N");
        var tenantKey = tenantId is null || tenantId == Guid.Empty ? null : tenantId.Value.ToString("N");
        return _results.Where(item => item.SubjectUserId == userKey && item.TenantId == tenantKey);
    }

    private static void Tombstone(KycScreeningResult result, string reason, DateTimeOffset erasedAt)
    {
        result.QueryFullName = null;
        result.QueryBirthdayTimeFrom = null;
        result.ErasedAt = erasedAt;
        result.ErasureReason = reason;
    }

    private static void Tombstone(KycScreeningMonitor monitor, string reason, DateTimeOffset erasedAt)
    {
        monitor.QueryFullName = null;
        monitor.QueryBirthdayTimeFrom = null;
        monitor.ErasedAt = erasedAt;
        monitor.ErasureReason = reason;
    }
}
