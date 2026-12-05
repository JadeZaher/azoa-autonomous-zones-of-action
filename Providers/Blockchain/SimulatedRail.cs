using AZOA.WebAPI.Services.Posture;

namespace AZOA.WebAPI.Providers.Blockchain;

/// <summary>One simulated-rail answer: whether it is switched on, whether this node may serve it, and why not.</summary>
public sealed record SimulatedRailDecision(bool Enabled, bool Available, string Posture, string? RefusalCode, string? RefusalReason);

/// <summary>
/// The Simulated chain as an ADDITIONAL rail beside live rails on a non-real-value node
/// (<c>Blockchain:SimulatedRail:Enabled</c>). See <c>Providers/Blockchain/AGENTS.md</c> §simulated-rail.
/// The posture half is <see cref="RealValuePosture.Evaluate"/>, the strictest real-value evaluator (shared with readiness).
/// </summary>
public static class SimulatedRail
{
    public const string EnabledConfigurationPath = "Blockchain:SimulatedRail:Enabled";
    public const string ChainType = "Simulated";

    public const string DisabledCode = "SIMULATED_RAIL_DISABLED";
    public const string RealValuePostureCode = "SIMULATED_RAIL_REAL_VALUE_POSTURE";
    public const string CrossRailCode = "SIMULATED_RAIL_CROSS_RAIL";

    public const string DisabledReason =
        "The Simulated chain is not served on this node: Blockchain:SimulatedRail:Enabled is off and Blockchain:Mode is not Simulated.";

    /// <summary>True only on an explicit <c>true</c>; absent or unparseable reads as off.</summary>
    public static bool IsEnabled(IConfiguration configuration)
        => bool.TryParse(configuration[EnabledConfigurationPath], out var enabled) && enabled;

    /// <summary>True when <paramref name="chainType"/> names the Simulated chain.</summary>
    public static bool IsSimulatedChain(string? chainType)
        => string.Equals(chainType?.Trim(), ChainType, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the whole node runs <c>Blockchain:Mode=Simulated</c> (every chain is simulated).</summary>
    public static bool IsGlobalSimulatedMode(IConfiguration configuration)
        => string.Equals(configuration["Blockchain:Mode"]?.Trim(), ChainType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Evaluates the switch against the live posture. Fail closed: real value anywhere refuses the rail.</summary>
    public static SimulatedRailDecision Evaluate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var enabled = IsEnabled(configuration);
        var posture = RealValuePosture.Evaluate(configuration);
        if (!enabled)
            return new(false, false, posture.Label, DisabledCode, DisabledReason);
        return !posture.RealValue
            ? new(true, true, posture.Label, null, null)
            : new(true, false, posture.Label, RealValuePostureCode,
                $"The simulated rail is refused on a real-value posture ({posture.Label}); "
                + "a node carrying real value must never serve synthetic settlement.");
    }

    /// <summary>True when a request naming the Simulated chain may be served: global Simulated mode, or the rail available.</summary>
    public static bool Serves(IConfiguration configuration)
        => IsGlobalSimulatedMode(configuration) || Evaluate(configuration).Available;

    /// <summary>The refusal for a Simulated-chain request on this node, or null when it is served.</summary>
    public static SimulatedRailDecision? RefusalFor(IConfiguration configuration)
    {
        if (IsGlobalSimulatedMode(configuration))
            return null;
        var decision = Evaluate(configuration);
        return decision.Available ? null : decision;
    }

    /// <summary>
    /// Boot guard: the switch on a real-value posture stops the host, whatever ASPNETCORE_ENVIRONMENT says.
    /// </summary>
    public static void GuardStartup(IConfiguration configuration)
    {
        var decision = Evaluate(configuration);
        if (decision.Enabled && !decision.Available)
            throw new InvalidOperationException(
                $"{EnabledConfigurationPath}=true on a real-value posture ({decision.Posture}). The simulated rail "
                + "serves synthetic settlement and is allowed only when no real value is armed (no mainnet, live fiat, "
                + "live commerce or real-value bridging). Turn the switch off or remove the real-value setting before starting.");
    }

    /// <summary>
    /// Refusal text when exactly one leg of a value movement is the Simulated chain on a node whose other rails are live,
    /// or null when both legs are on the same side. Global Simulated mode never refuses: every leg is simulated there.
    /// </summary>
    public static string? CrossRailRefusal(IConfiguration configuration, string? firstChain, string? secondChain)
    {
        if (IsGlobalSimulatedMode(configuration))
            return null;
        return IsSimulatedChain(firstChain) != IsSimulatedChain(secondChain)
            ? $"{CrossRailCode}: value on the Simulated rail cannot move to or from a live rail, fiat, or another chain's reserve "
              + $"({firstChain} → {secondChain})."
            : null;
    }
}

/// <summary>Thrown by the provider factory when a Simulated-chain request reaches a node that does not serve the rail.</summary>
public sealed class SimulatedRailUnavailableException(SimulatedRailDecision decision)
    : InvalidOperationException($"{decision.RefusalCode}: {decision.RefusalReason}")
{
    public SimulatedRailDecision Decision { get; } = decision;
}

/// <summary>
/// Rail-specific fixed-window limiter for simulated mints and creations, partitioned by the calling account
/// (<c>Blockchain:SimulatedRail:RateLimit:PermitsPerMinute</c>, default 30). See AGENTS.md §simulated-rail.
/// </summary>
public static class SimulatedRailRateLimiter
{
    public const string PermitsPerMinutePath = "Blockchain:SimulatedRail:RateLimit:PermitsPerMinute";
    public const int DefaultPermitsPerMinute = 30;
    public const string RateLimitedCode = "SIMULATED_RAIL_RATE_LIMITED";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Threading.RateLimiting.PartitionedRateLimiter<string>> Limiters = new();

    /// <summary>Takes one permit for <paramref name="partition"/>; false when the caller's window is spent.</summary>
    public static bool TryAcquire(IConfiguration configuration, string partition)
    {
        var permits = Math.Clamp(configuration.GetValue(PermitsPerMinutePath, DefaultPermitsPerMinute), 1, 10_000);
        var limiter = Limiters.GetOrAdd(permits, limit => System.Threading.RateLimiting.PartitionedRateLimiter.Create<string, string>(
            key => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(key, _ =>
                new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                {
                    PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
                })));
        using var lease = limiter.AttemptAcquire(partition);
        return lease.IsAcquired;
    }

    /// <summary>Refusal text for a spent window.</summary>
    public static string Refusal => $"{RateLimitedCode}: too many simulated mints or creations for this account; retry within a minute.";
}
