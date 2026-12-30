// SPDX-License-Identifier: UNLICENSED

using System.Buffers.Text;
using System.Text.Json;
using AZOA.WebAPI.Services.Commerce.Credentials;
using Microsoft.AspNetCore.DataProtection;

namespace AZOA.WebAPI.Services.Commerce.Payees;

/// <summary>
/// Issues and validates opaque, host-key-protected claim tokens that let a first-party AZOA user
/// accept a partner-invited payee whose external <c>subject</c> differs from the user's AZOA id.
/// </summary>
public sealed class CommercePayeeClaimToken(IDataProtectionProvider dataProtectionProvider)
{
    public const string Purpose = "AZOA.Commerce.PayeeClaim.v1";

    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector(Purpose);

    public string Issue(string payeeId, string subProductId, string bindingId, string subject, DateTimeOffset expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payeeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(subProductId);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);

        var normalizedPayeeId = CommercePayeeId.PayeeKeyOf(payeeId) ?? payeeId.Trim();
        var normalizedBindingId = CommerceBindingId.KeyOf(bindingId) ?? bindingId.Trim();
        var payload = new ClaimPayload(
            normalizedPayeeId,
            subProductId.Trim(),
            normalizedBindingId,
            subject.Trim(),
            expiresAt.ToUnixTimeMilliseconds());

        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        var protectedBytes = _protector.Protect(json);
        return Base64Url.EncodeToString(protectedBytes);
    }

    public bool Validate(
        string? token,
        string expectedPayeeId,
        string expectedSubProductId,
        string expectedBindingId,
        string expectedSubject,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(token)
            || string.IsNullOrWhiteSpace(expectedPayeeId)
            || string.IsNullOrWhiteSpace(expectedSubProductId)
            || string.IsNullOrWhiteSpace(expectedBindingId)
            || string.IsNullOrWhiteSpace(expectedSubject))
        {
            return false;
        }

        try
        {
            var protectedBytes = Base64Url.DecodeFromChars(token.Trim());
            var json = _protector.Unprotect(protectedBytes);
            var payload = JsonSerializer.Deserialize<ClaimPayload>(json);
            if (payload is null)
                return false;

            if (now.ToUnixTimeMilliseconds() > payload.Exp)
                return false;

            var normalizedExpectedPayeeId = CommercePayeeId.PayeeKeyOf(expectedPayeeId) ?? expectedPayeeId.Trim();
            var normalizedExpectedBindingId = CommerceBindingId.KeyOf(expectedBindingId) ?? expectedBindingId.Trim();

            return string.Equals(payload.PayeeId, normalizedExpectedPayeeId, StringComparison.Ordinal)
                && string.Equals(payload.SubProductId, expectedSubProductId.Trim(), StringComparison.Ordinal)
                && string.Equals(payload.BindingId, normalizedExpectedBindingId, StringComparison.Ordinal)
                && string.Equals(payload.Subject, expectedSubject.Trim(), StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private sealed record ClaimPayload(
        string PayeeId,
        string SubProductId,
        string BindingId,
        string Subject,
        long Exp);
}
