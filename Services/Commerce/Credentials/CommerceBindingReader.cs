// SPDX-License-Identifier: UNLICENSED
// Reads commerce_credential_binding rows for the resolver; see Services/Commerce/Credentials/AGENTS.md.

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Commerce.Credentials;

/// <summary>Binding rows as the resolver needs them. Read-only; registration and state changes live elsewhere.</summary>
public interface ICommerceBindingReader
{
    Task<CommerceCredentialBinding?> GetAsync(string bindingKey, CancellationToken ct);

    /// <summary>All <c>active</c> bindings of (sub-product, environment); the unique claim index keeps this at most one.</summary>
    Task<IReadOnlyList<CommerceCredentialBinding>> FindActiveAsync(string subProductId, string environment, CancellationToken ct);
}

/// <summary>SurrealDB reader over the committed <c>commerce_credential_binding</c> schema.</summary>
public sealed class SurrealCommerceBindingReader(ISurrealExecutor executor) : ICommerceBindingReader
{
    public Task<CommerceCredentialBinding?> GetAsync(string bindingKey, CancellationToken ct) =>
        executor.QuerySingleAsync<CommerceCredentialBinding>(SurrealQuery<CommerceCredentialBinding>.Key(bindingKey), ct);

    public async Task<IReadOnlyList<CommerceCredentialBinding>> FindActiveAsync(string subProductId, string environment, CancellationToken ct)
    {
        var rows = await executor.QueryAsync<CommerceCredentialBinding>(SurrealQuery<CommerceCredentialBinding>.From()
            .Where(row => row.SubProductId == subProductId && row.Environment == environment && row.State == "active")
            .Limit(2), ct);
        return rows?.ToList() ?? [];
    }
}

/// <summary>Binding id forms: <c>commerce_credential_binding:k</c> (a record link on a money row) or the bare key.</summary>
public static class CommerceBindingId
{
    public const string TablePrefix = CommerceCredentialBinding.SchemaNameConst + ":";

    public static string? KeyOf(string? bindingId)
    {
        if (string.IsNullOrWhiteSpace(bindingId)) return null;
        var key = bindingId.StartsWith(TablePrefix, StringComparison.Ordinal) ? bindingId[TablePrefix.Length..] : bindingId;
        key = key.Trim('⟨', '⟩', '`');
        return key.Length == 0 || key.Contains(':') ? null : key;
    }

    public static string Canonical(string key) => TablePrefix + key;
}
