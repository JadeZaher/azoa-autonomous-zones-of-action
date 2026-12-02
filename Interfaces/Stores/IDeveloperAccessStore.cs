using AZOA.WebAPI.Persistence.SurrealDb.Models;

namespace AZOA.WebAPI.Interfaces.Stores;

/// <summary>Developer-access requests (one row per member) and their append-only audit; see <c>Services/DeveloperAccess/AGENTS.md</c>.</summary>
public interface IDeveloperAccessStore
{
    /// <summary>Reads a member's request row, or null.</summary>
    Task<DeveloperAccessRequest?> GetAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Lists request rows newest first, optionally for one status.</summary>
    Task<IReadOnlyList<DeveloperAccessRequest>> ListAsync(string? status, int limit, CancellationToken ct = default);

    /// <summary>Creates the member's row (expected null) or replaces a decided (declined, or approved-then-revoked) one at the exact expected version, with its audit, in one transaction; false means a concurrent writer won.</summary>
    Task<bool> TryOpenAsync(DeveloperAccessRequest candidate, long? expectedVersion, DeveloperAccessAudit audit, CancellationToken ct = default);

    /// <summary>Moves a pending row to a decided state at the exact version, with its audit, in one transaction; false means it was no longer pending at that version.</summary>
    Task<bool> TryDecideAsync(DeveloperAccessRequest current, string status, string decidedBy, string? reason, DateTimeOffset at,
        DeveloperAccessAudit audit, CancellationToken ct = default);

    /// <summary>Appends one audit row (used for refused attempts).</summary>
    Task AppendAuditAsync(DeveloperAccessAudit audit, CancellationToken ct = default);

    /// <summary>Lists audit rows newest first, optionally for one member.</summary>
    Task<IReadOnlyList<DeveloperAccessAudit>> ListAuditAsync(Guid? userId, int limit, CancellationToken ct = default);
}
