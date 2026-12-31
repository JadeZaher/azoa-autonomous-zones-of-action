// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Payouts;

/// <summary>Opt-in step-up approval gate evaluated before executing commerce payout runs.</summary>
public interface ICommercePayoutApprovalGate
{
    bool Validate(
        string subProductId,
        string environment,
        string? signatureHeader,
        string? timestampHeader,
        out string? failureReason);
}

/// <summary>
/// Validates HMAC-SHA256 step-up approval headers (<c>X-Azoa-Payout-Approval</c> and
/// <c>X-Azoa-Payout-Approval-Timestamp</c>) over <c>subProductId|environment|timestamp</c> within a 5-minute replay
/// window using constant-time comparison. No-op allow when <see cref="CommerceMoneyOptions.RequirePayoutStepUpApproval"/>
/// is <c>false</c>.
/// </summary>
public sealed class HmacPayoutApprovalGate(
    IOptions<CommerceMoneyOptions> options,
    TimeProvider? clock = null) : ICommercePayoutApprovalGate
{
    public const string ApprovalHeader = "X-Azoa-Payout-Approval";
    public const string TimestampHeader = "X-Azoa-Payout-Approval-Timestamp";
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public bool Validate(
        string subProductId,
        string environment,
        string? signatureHeader,
        string? timestampHeader,
        out string? failureReason)
    {
        if (!options.Value.RequirePayoutStepUpApproval)
        {
            failureReason = null;
            return true;
        }

        var secret = options.Value.PayoutStepUpSecret;
        if (string.IsNullOrWhiteSpace(secret))
        {
            failureReason = "Payout step-up approval is enabled, but PayoutStepUpSecret is not configured.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(signatureHeader) || string.IsNullOrWhiteSpace(timestampHeader))
        {
            failureReason = "Payout step-up approval headers are required.";
            return false;
        }

        var trimmedTimestamp = timestampHeader.Trim();
        if (!TryParseTimestamp(trimmedTimestamp, out var parsedTimestamp))
        {
            failureReason = "Invalid payout step-up approval timestamp.";
            return false;
        }

        var skew = _clock.GetUtcNow() - parsedTimestamp;
        if (skew.Duration() > MaxClockSkew)
        {
            failureReason = "Payout step-up approval timestamp is outside the 5-minute replay window.";
            return false;
        }

        var normalizedEnv = environment?.Trim().ToLowerInvariant() ?? string.Empty;
        var payload = $"{subProductId?.Trim()}|{normalizedEnv}|{trimmedTimestamp}";
        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var expectedBytes = HMACSHA256.HashData(keyBytes, payloadBytes);

        var rawSig = signatureHeader.Trim();
        if (rawSig.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
            rawSig = rawSig["sha256=".Length..];

        byte[] suppliedBytes;
        try
        {
            suppliedBytes = Convert.FromHexString(rawSig);
        }
        catch (FormatException)
        {
            failureReason = "Invalid payout step-up approval signature format.";
            return false;
        }

        if (suppliedBytes.Length != expectedBytes.Length
            || !CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes))
        {
            failureReason = "Payout step-up approval signature verification failed.";
            return false;
        }

        failureReason = null;
        return true;
    }

    private static bool TryParseTimestamp(string raw, out DateTimeOffset timestamp)
    {
        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds))
        {
            try
            {
                timestamp = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                timestamp = default;
                return false;
            }
        }

        return DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }
}
