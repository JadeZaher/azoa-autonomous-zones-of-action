using System.Collections.Concurrent;

namespace AZOA.WebAPI.Services.McpConnector;

/// <summary>
/// Process-local fixed-window counters for the connector (token requests per client and per grant, metadata fetches per
/// registrable domain and globally). Bounded: when full, only windows that have already ended are evicted, so a flood of
/// new keys can never reset the counters of everyone else. Singleton.
/// </summary>
public sealed class McpBudget(TimeProvider clock)
{
    private const int MaxKeys = 50_000;
    private readonly ConcurrentDictionary<string, (long Window, int Count)> counters = new(StringComparer.Ordinal);

    /// <summary>Takes one unit from <paramref name="key"/>'s budget of <paramref name="limit"/> per <paramref name="window"/>; false when spent.</summary>
    public bool TryTake(string key, int limit, TimeSpan window)
    {
        var current = clock.GetUtcNow().ToUnixTimeMilliseconds() / (long)window.TotalMilliseconds;
        if (counters.Count >= MaxKeys && !counters.ContainsKey(key))
        {
            foreach (var stale in counters.Where(pair => pair.Value.Window < current).Select(pair => pair.Key).Take(MaxKeys / 10).ToList())
                counters.TryRemove(stale, out _);
            if (counters.Count >= MaxKeys) return false; // every tracked key is live: refuse new ones rather than reset anyone
        }
        var updated = counters.AddOrUpdate(key, _ => (current, 1), (_, value) => value.Window == current ? (current, value.Count + 1) : (current, 1));
        return updated.Count <= Math.Max(1, limit);
    }
}
