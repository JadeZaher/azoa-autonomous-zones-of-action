// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Services.Actions;

namespace AZOA.WebAPI.Services.Fiat.OffRamp;

/// <summary>
/// <see cref="IRailDestinationDirectory"/> for the USD fiat rail (<see cref="FiatRailIds.UsdRail"/>).
/// </summary>
/// <remarks>
/// Delegates to <see cref="IPayoutAccountService.RequireReadyAccountAsync"/> so the pre-execution
/// workflow gate checks the same live connected-account readiness (<c>transfers</c> active AND
/// <c>payouts_enabled</c>) as the off-ramp itself. Fails closed on missing user id, refusal,
/// empty account id, or any exception.
/// </remarks>
public sealed class FiatRailDestinationDirectory : IRailDestinationDirectory
{
    private readonly IPayoutAccountService _payoutAccounts;
    private readonly ILogger<FiatRailDestinationDirectory> _logger;

    public FiatRailDestinationDirectory(
        IPayoutAccountService payoutAccounts,
        ILogger<FiatRailDestinationDirectory> logger)
    {
        _payoutAccounts = payoutAccounts ?? throw new ArgumentNullException(nameof(payoutAccounts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string RailId => FiatRailIds.UsdRail;

    /// <inheritdoc />
    public async Task<bool> HasUsableDestinationAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            return false;

        try
        {
            var ready = await _payoutAccounts.RequireReadyAccountAsync(userId, ct);
            return !ready.IsError && !string.IsNullOrWhiteSpace(ready.Result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Fiat rail destination check failed closed ({ExceptionType}).",
                ex.GetType().Name);
            return false;
        }
    }
}
