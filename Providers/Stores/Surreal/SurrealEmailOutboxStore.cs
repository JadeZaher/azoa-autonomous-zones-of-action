using AZOA.WebAPI.Persistence.SurrealDb.Models;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Providers.Stores.Surreal;

/// <summary>Audit copy of provider-bound mail; see Services/Auth/AGENTS.md section email.</summary>
public sealed class SurrealEmailOutboxStore(ISurrealExecutor executor)
{
    public async Task CreateAsync(EmailOutbox row, CancellationToken ct)
        => (await executor.ExecuteAsync(SurrealWriter.Create(row), ct)).EnsureAllOk();

    public Task<EmailOutbox?> GetAsync(Guid id, CancellationToken ct)
        => executor.QuerySingleAsync<EmailOutbox>(SurrealQuery<EmailOutbox>.Key(id.ToString("N")), ct);

    /// <summary>queued -> sent|failed; the typed builder refuses null, so absent optional fields are simply not set.</summary>
    public async Task CompleteAsync(string id, string status, string? providerMessageId, string? errorCode, long attempts, DateTimeOffset now, CancellationToken ct)
    {
        var update = SurrealWriter.UpdateOnly<EmailOutbox>(id)
            .Where(row => row.Status == EmailOutbox.StatusQueued)
            .Set(row => row.Status, status).Set(row => row.Attempts, attempts).Set(row => row.UpdatedAt, now);
        if (providerMessageId is not null) update = update.Set(row => row.ProviderMessageId, providerMessageId);
        if (errorCode is not null) update = update.Set(row => row.ErrorCode, errorCode);
        (await executor.ExecuteAsync(update.Build(), ct)).EnsureAllOk();
    }
}
