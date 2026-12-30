// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;

namespace AZOA.WebAPI.Services.Commerce.Payees;

/// <summary>Persistence seam for commerce payees, connected accounts, and sub-product authority lookups.</summary>
public interface ICommercePayeeStore
{
    Task<SubProductState?> GetSubProductStateAsync(string subProductId, CancellationToken ct = default);

    Task<CommercePayee?> GetPayeeAsync(string payeeId, CancellationToken ct = default);

    Task<CommercePayee?> FindPayeeByBindingSubjectKindAsync(string bindingId, string subject, string kind, CancellationToken ct = default);

    /// <summary>Lists all payees linked to the given connected account record id.</summary>
    Task<IReadOnlyList<CommercePayee>> ListPayeesByConnectedAccountAsync(string connectedAccountId, CancellationToken ct = default);

    /// <summary>Inserts a new payee; returns <c>false</c> when the unique (binding, subject, kind) row already exists.</summary>
    Task<bool> TryCreatePayeeAsync(CommercePayee payee, CancellationToken ct = default);

    /// <summary>Atomically transitions an <c>invited</c> payee to <c>active</c> and links its connected account.</summary>
    Task<bool> ActivatePayeeAsync(string payeeId, string connectedAccountId, DateTimeOffset acceptedAt, CancellationToken ct = default);

    Task<CommerceConnectedAccount?> GetConnectedAccountAsync(string connectedAccountId, CancellationToken ct = default);

    Task<CommerceConnectedAccount?> FindConnectedAccountBySubjectAsync(string environment, string platformAccountId, string subject, CancellationToken ct = default);

    Task<CommerceConnectedAccount?> FindConnectedAccountByStripeIdAsync(string environment, string platformAccountId, string stripeAccountId, CancellationToken ct = default);

    /// <summary>Inserts a new connected account; returns <c>false</c> when a unique key collision occurs.</summary>
    Task<bool> TryCreateConnectedAccountAsync(CommerceConnectedAccount account, CancellationToken ct = default);

    /// <summary>Updates the stored capability status (<c>inactive</c>, <c>active</c>, or <c>restricted</c>).</summary>
    Task<bool> UpdateConnectedAccountCapabilityStatusAsync(string connectedAccountId, string capabilityStatus, CancellationToken ct = default);
}

/// <summary>Canonical record-id helpers and deterministic keys for payee and connected-account tables.</summary>
public static class CommercePayeeId
{
    public const string PayeePrefix = CommercePayee.SchemaNameConst + ":";
    public const string ConnectedAccountPrefix = CommerceConnectedAccount.SchemaNameConst + ":";

    public static string? PayeeKeyOf(string? payeeId) => KeyOf(payeeId, PayeePrefix);

    public static string? ConnectedAccountKeyOf(string? connectedAccountId) => KeyOf(connectedAccountId, ConnectedAccountPrefix);

    public static string CanonicalPayee(string key) => PayeePrefix + (PayeeKeyOf(key) ?? key);

    public static string CanonicalConnectedAccount(string key) => ConnectedAccountPrefix + (ConnectedAccountKeyOf(key) ?? key);

    public static string DeterministicPayeeKey(string bindingKey, string subject, string kind)
        => HashKey($"{bindingKey}|{subject}|{kind}");

    public static string DeterministicConnectedAccountKey(string environment, string platformAccountId, string subject)
        => HashKey($"{environment}|{platformAccountId}|{subject}");

    private static string? KeyOf(string? id, string tablePrefix)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var key = id.StartsWith(tablePrefix, StringComparison.Ordinal) ? id[tablePrefix.Length..] : id;
        key = key.Trim('⟨', '⟩', '`');
        return key.Length == 0 || key.Contains(':') ? null : key;
    }

    private static string HashKey(string composite)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(composite))).ToLowerInvariant();
}
