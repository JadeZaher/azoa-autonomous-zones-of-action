namespace AZOA.WebAPI.Interfaces.Stores;

/// <summary>Atomic per-member authoring caps that survive deleting what they count; see <c>Managers/AGENTS.md</c> §member-authoring.</summary>
public interface IMemberAuthoringCounterStore
{
    /// <summary>
    /// Takes one slot for the member and kind, or returns false when the cap is reached. The check and the increment are one
    /// version compare-and-set, so parallel callers admit at most <paramref name="max"/>. A non-null <paramref name="window"/> resets
    /// the count once it has elapsed since the window started.
    /// </summary>
    Task<bool> TryAdmitAsync(Guid userId, string kind, int max, TimeSpan? window, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>Gives one slot back (for example after a delete); never goes below zero.</summary>
    Task ReleaseAsync(Guid userId, string kind, CancellationToken ct = default);
}
