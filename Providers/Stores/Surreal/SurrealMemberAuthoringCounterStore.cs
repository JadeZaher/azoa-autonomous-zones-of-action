using AZOA.WebAPI.Core.Surreal;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <inheritdoc/>
public sealed class SurrealMemberAuthoringCounterStore(ISurrealExecutor executor) : IMemberAuthoringCounterStore
{
    private const int MaxAttempts = 12;
    private const string ConflictMarker = "MEMBER_COUNTER_CONFLICT";
    private const string ConflictGuard = "IF $_counter_state = NONE OR $_counter_state = [] { THROW 'MEMBER_COUNTER_CONFLICT' }";

    /// <summary>Record key for a (member, kind) pair.</summary>
    public static string RecordKey(Guid userId, string kind) => $"{userId:N}_{kind}";

    /// <inheritdoc/>
    public async Task<bool> TryAdmitAsync(Guid userId, string kind, int max, TimeSpan? window, DateTimeOffset now, CancellationToken ct = default)
    {
        var key = RecordKey(userId, kind);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var row = await executor.QuerySingleAsync<MemberAuthoringCounter>(SurrealQuery<MemberAuthoringCounter>.Key(key), ct);
            if (row is null)
            {
                var created = new MemberAuthoringCounter { Id = key, UserId = userId.ToString("N"), Kind = kind, Count = 1, WindowStart = now, Version = 0 };
                if (await TryAsync(SurrealWriter.Create(created), ct)) return true;
                continue;
            }
            var expired = window is { } span && now - row.WindowStart >= span;
            var count = expired ? 0 : row.Count;
            if (count >= max) return false;
            var expected = row.Version;
            var start = expired ? now : row.WindowStart;
            var next = count + 1;
            var update = SurrealWriter.UpdateOnly<MemberAuthoringCounter>(key)
                .Where(item => item.Version == expected)
                .Set(item => item.Count, next)
                .Set(item => item.WindowStart, start)
                .Set(item => item.Version, expected + 1);
            if (await TryAsync(Cas(update.Build()), ct)) return true;
        }
        return false; // sustained contention: refuse rather than risk exceeding the cap
    }

    /// <inheritdoc/>
    public async Task ReleaseAsync(Guid userId, string kind, CancellationToken ct = default)
    {
        var key = RecordKey(userId, kind);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var row = await executor.QuerySingleAsync<MemberAuthoringCounter>(SurrealQuery<MemberAuthoringCounter>.Key(key), ct);
            if (row is null || row.Count <= 0) return;
            var expected = row.Version;
            var next = row.Count - 1;
            var update = SurrealWriter.UpdateOnly<MemberAuthoringCounter>(key)
                .Where(item => item.Version == expected)
                .Set(item => item.Count, next)
                .Set(item => item.Version, expected + 1);
            if (await TryAsync(Cas(update.Build()), ct)) return;
        }
    }

    // raw: the guard turns "no row matched the version" into a conflict the caller retries.
    private static SurrealQuery Cas(SurrealQuery update)
        => SurrealQuery.Combine(SurrealGeneratedStatementScope.Assign(update, "counter_state", "_counter_state"), SurrealQuery.Of(ConflictGuard));

    // A lost compare-and-set or a duplicate create is a normal outcome (false); anything else bubbles.
    private async Task<bool> TryAsync(SurrealQuery statement, CancellationToken ct)
    {
        try
        {
            var response = await executor.ExecuteAsync(statement, ct);
            response.EnsureAllOk();
            return true;
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message)
            || exception.Message.Contains(ConflictMarker, StringComparison.Ordinal)
            || exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }
}
