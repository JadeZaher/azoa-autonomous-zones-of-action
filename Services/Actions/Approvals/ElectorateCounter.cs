using AZOA.WebAPI.Providers.Stores.Surreal;

namespace AZOA.WebAPI.Services.Actions.Approvals;

/// <summary>How many members an election created by this tenant would have (the electorate is fixed at creation).</summary>
public interface IElectorateCounter
{
    Task<int> CountAsync(Guid tenant, CancellationToken ct);
}

/// <summary>Counts through the same query ConsumerGovernanceService.CreateAsync snapshots the electorate with.</summary>
public sealed class GovernanceElectorateCounter(SurrealGovernanceStore store) : IElectorateCounter
{
    public async Task<int> CountAsync(Guid tenant, CancellationToken ct) => (await store.MembersAsync(tenant.ToString("N"), ct)).Length;
}
