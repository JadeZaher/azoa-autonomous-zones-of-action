namespace AZOA.WebAPI.Core;

/// <summary>Response labelling for the Simulated chain: <c>simulated: true</c> on every wallet, asset, balance and receipt it backs.</summary>
public static class SimulatedChainLabel
{
    /// <summary>True when <paramref name="chainType"/> names the Simulated chain.</summary>
    public static bool IsChain(string? chainType)
        => string.Equals(chainType?.Trim(), "Simulated", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="identifier"/> carries the reserved <c>sim:</c> marker (address or tx id).</summary>
    public static bool IsMarked(string? identifier)
        => identifier is not null && identifier.StartsWith("sim:", StringComparison.Ordinal);
}
