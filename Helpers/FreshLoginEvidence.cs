using System.Globalization;
using System.Security.Claims;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Interfaces.Stores;

namespace AZOA.WebAPI.Helpers;

/// <summary>Recent-login evidence: <c>auth_time</c> inside <paramref name="window"/> and the signed <c>auth_cut</c> equal to the member's current watermark.</summary>
public static class FreshLoginEvidence
{
    public static async Task<bool> IsFreshAsync(ClaimsPrincipal principal, Guid subject, IUserStore users, TimeProvider clock, TimeSpan window, CancellationToken ct)
    {
        if (!long.TryParse(principal.FindFirst(AzoaClaims.AuthTime)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var authTime)
            || clock.GetUtcNow() - DateTimeOffset.FromUnixTimeSeconds(authTime) > window)
            return false;
        var loaded = await users.GetByIdAsync(subject, ct);
        if (loaded.IsError || loaded.Result is not { } user || !user.IsActive) return false;
        return user.AuthNotBefore is not { } cut
            || (principal.FindAll(AzoaClaims.AuthCut).Count() == 1
                && string.Equals(principal.FindFirst(AzoaClaims.AuthCut)?.Value, AuthWatermark.FormatCut(cut), StringComparison.Ordinal));
    }
}
