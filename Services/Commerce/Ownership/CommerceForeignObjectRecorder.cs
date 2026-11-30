// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Commerce.Ownership;

/// <summary>Quarantines an object neither rail owns (spec 8.4 step 4): counted, never acted on, never adopted.</summary>
public sealed class CommerceForeignObjectRecorder
{
    // Atomic upsert on a deterministic record id: concurrent deliveries cannot double-insert or lose a count.
    private const string UpsertStatement =
        "UPSERT type::record('stripe_foreign_object', $_key) SET environment = $_env, stripe_account_id = $_acct, "
        + "object_type = $_type, stripe_id = $_sid, hints = hints ?? $_hints, first_seen = first_seen ?? time::now(), "
        + "count = (count ?? 0) + 1 RETURN AFTER";

    private readonly ISurrealExecutor _executor;

    public CommerceForeignObjectRecorder(ISurrealExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    /// <summary>Records one sighting; returns the running count for the object.</summary>
    public async Task<AZOAResult<long>> RecordAsync(
        string environment, string stripeAccountId, string objectType, string stripeId,
        IReadOnlyDictionary<string, string>? hints = null, CancellationToken ct = default)
    {
        try
        {
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{environment}|{stripeAccountId}|{stripeId}"))).ToLowerInvariant();
            var query = SurrealQuery.Of(UpsertStatement)
                .WithParam("_key", key).WithParam("_env", environment).WithParam("_acct", stripeAccountId)
                .WithParam("_type", objectType).WithParam("_sid", stripeId)
                .WithParam("_hints", hints?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? new Dictionary<string, string>());
            var rows = await _executor.QueryAsync<StripeForeignObject>(query, ct);
            var row = rows?.FirstOrDefault();
            return row is null
                ? AZOAResult<long>.Failure("The foreign-object record was not returned.")
                : AZOAResult<long>.Success(row.Count);
        }
        catch (Exception ex)
        {
            return new AZOAResult<long>().CaptureException(ex, $"Foreign-object record failed: {ex.Message}");
        }
    }
}
