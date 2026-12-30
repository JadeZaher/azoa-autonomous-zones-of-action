// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;

namespace AZOA.WebAPI.Services.Commerce.Ledger;

/// <summary>SHA-256 hash chain helper for immutable commerce rows (I13).</summary>
public static class CommerceHashChain
{
    /// <summary>Computes the lowercase hex SHA-256 digest of <c>(prevHash ?? "GENESIS") + "|" + payload</c>.</summary>
    public static string Compute(string? prevHash, string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var input = $"{prevHash ?? "GENESIS"}|{payload}";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>Computes the lowercase hex SHA-256 digest of an arbitrary canonical string.</summary>
    public static string HashPayload(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    /// <summary>Creates a compact sortable record key without colons or braces.</summary>
    public static string NewKey() => Guid.NewGuid().ToString("N");
}
