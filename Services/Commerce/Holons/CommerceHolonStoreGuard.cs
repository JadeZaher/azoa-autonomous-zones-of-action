// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Services.Commerce.Holons;

/// <summary>
/// <see cref="IHolonStore"/> decorator that blocks creates, updates, deletes, type swaps,
/// and transfer reservations on <c>Commerce*</c> holons unless <see cref="CommerceHolonWriteScope.IsActive"/>.
/// </summary>
public sealed class CommerceHolonStoreGuard(IHolonStore inner) : IHolonStore
{
    public const string RefusalMessage =
        "Commerce holons are protected and cannot be mutated outside CommerceHolonWriteScope.";

    private const string HolonNotFoundMessage = "Holon not found.";

    private readonly IHolonStore _inner = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <inheritdoc />
    public Task<AZOAResult<IHolon>> GetByIdAsync(Guid id, CancellationToken ct = default)
        => _inner.GetByIdAsync(id, ct);

    /// <inheritdoc />
    public Task<AZOAResult<IEnumerable<IHolon>>> QueryAsync(HolonQueryRequest? query = null, CancellationToken ct = default)
        => _inner.QueryAsync(query, ct);

    /// <inheritdoc />
    public async Task<AZOAResult<IHolon>> UpsertAsync(IHolon holon, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(holon);

        if (CommerceHolonWriteScope.IsActive)
            return await _inner.UpsertAsync(holon, ct);

        if (CommerceHolonTypes.IsCommerceHolonType(holon.AssetType))
            return AZOAResult<IHolon>.Failure(RefusalMessage);

        if (holon.Id != Guid.Empty)
        {
            var existing = await _inner.GetByIdAsync(holon.Id, ct);
            if (!IsNotFound(existing))
            {
                if (existing.IsError)
                    return AZOAResult<IHolon>.Failure(existing.Message);
                if (CommerceHolonTypes.IsCommerceHolonType(existing.Result?.AssetType))
                    return AZOAResult<IHolon>.Failure(RefusalMessage);
            }
        }

        return await _inner.UpsertAsync(holon, ct);
    }

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        if (CommerceHolonWriteScope.IsActive)
            return await _inner.DeleteAsync(id, ct);

        var refusal = await CheckExistingAllowedAsync(id, ct);
        if (refusal is not null)
            return refusal;

        return await _inner.DeleteAsync(id, ct);
    }

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> TryReserveNftTransferAsync(
        Guid holonId, Guid sourceUserId, Guid targetUserId, string settlementKey, CancellationToken ct = default)
    {
        if (!CommerceHolonWriteScope.IsActive)
        {
            var refusal = await CheckExistingAllowedAsync(holonId, ct);
            if (refusal is not null)
                return refusal;
        }

        return await _inner.TryReserveNftTransferAsync(holonId, sourceUserId, targetUserId, settlementKey, ct);
    }

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> FinalizeReservedNftTransferAsync(
        Guid holonId, Guid sourceUserId, Guid targetUserId, string settlementKey, CancellationToken ct = default)
    {
        if (!CommerceHolonWriteScope.IsActive)
        {
            var refusal = await CheckExistingAllowedAsync(holonId, ct);
            if (refusal is not null)
                return refusal;
        }

        return await _inner.FinalizeReservedNftTransferAsync(holonId, sourceUserId, targetUserId, settlementKey, ct);
    }

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> ReleaseNftTransferReservationAsync(
        Guid holonId, Guid sourceUserId, string settlementKey, CancellationToken ct = default)
    {
        if (!CommerceHolonWriteScope.IsActive)
        {
            var refusal = await CheckExistingAllowedAsync(holonId, ct);
            if (refusal is not null)
                return refusal;
        }

        return await _inner.ReleaseNftTransferReservationAsync(holonId, sourceUserId, settlementKey, ct);
    }

    private async Task<AZOAResult<bool>?> CheckExistingAllowedAsync(Guid id, CancellationToken ct)
    {
        var existing = await _inner.GetByIdAsync(id, ct);
        if (IsNotFound(existing))
            return null;
        if (existing.IsError)
            return AZOAResult<bool>.Failure(existing.Message, false);
        if (CommerceHolonTypes.IsCommerceHolonType(existing.Result?.AssetType))
            return AZOAResult<bool>.Failure(RefusalMessage, false);
        return null;
    }

    private static bool IsNotFound(AZOAResult<IHolon> result)
        => result.IsError && string.Equals(result.Message, HolonNotFoundMessage, StringComparison.Ordinal);
}
