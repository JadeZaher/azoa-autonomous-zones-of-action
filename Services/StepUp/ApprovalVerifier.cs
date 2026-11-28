// SPDX-License-Identifier: UNLICENSED

using System.Buffers.Text;
using System.Text;
using System.Text.Json.Nodes;
using AZOA.WebAPI.Models.StepUp;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>One enrolled public key of a device.</summary>
public sealed record EnrolledKey(string Alg, string KeyId, byte[] PublicKey);

/// <summary>
/// Hybrid verification, a 1:1 port of the authenticator's <c>verifyApproval</c> (verify.ts). The node verifies its own
/// stored canonical request; the device only contributes signatures. Returns null on success, else the failure code.
/// </summary>
public sealed class ApprovalVerifier(IEnumerable<IStepUpSignatureSuite> suites)
{
    private readonly Dictionary<string, IStepUpSignatureSuite> _suites =
        suites.ToDictionary(suite => suite.Algorithm, StringComparer.Ordinal);

    /// <summary>The suite for <paramref name="algorithm"/>, or null.</summary>
    public IStepUpSignatureSuite? Suite(string algorithm) => _suites.GetValueOrDefault(algorithm);

    /// <summary>Verifies <paramref name="signatures"/> over the stored <paramref name="requestCanonical"/>.</summary>
    public string? Verify(string requestCanonical, IReadOnlyList<EnrolledKey> enrolled,
        IReadOnlyCollection<string> requiredAlgorithms, IReadOnlyList<SignatureEntryDto> signatures, long nowSeconds)
    {
        JsonNode? request;
        try { request = JsonNode.Parse(requestCanonical); }
        catch (System.Text.Json.JsonException) { return "CONTEXT_MISMATCH"; }

        if (request?["context"]?.GetValue<string>() != ApprovalEnvelope.Context) return "CONTEXT_MISMATCH";
        if (nowSeconds >= request["expiresAt"]!.GetValue<long>()) return "EXPIRED";
        var action = request["action"]!;
        if (ApprovalEnvelope.DigestDetail(action["detail"]!.DeepClone()) != action["digest"]!.GetValue<string>())
            return "DIGEST_MISMATCH";

        foreach (var algorithm in requiredAlgorithms)
            if (!enrolled.Any(key => key.Alg == algorithm)) return "POLICY_UNMET";

        var byKey = new Dictionary<string, SignatureEntryDto>(StringComparer.Ordinal);
        foreach (var entry in signatures)
            if (!byKey.TryAdd(entry.Alg + "/" + entry.KeyId, entry)) return "UNEXPECTED_SIGNATURE";
        foreach (var entry in signatures)
            if (!enrolled.Any(key => key.Alg == entry.Alg && key.KeyId == entry.KeyId)) return "UNEXPECTED_SIGNATURE";

        var payload = Encoding.UTF8.GetBytes(requestCanonical);
        foreach (var key in enrolled)
        {
            if (!_suites.TryGetValue(key.Alg, out var suite)) return "UNSUPPORTED_ALGORITHM";
            if (!byKey.TryGetValue(key.Alg + "/" + key.KeyId, out var entry)) return "MISSING_SIGNATURE";
            if (!TryDecode(entry.Sig, out var signature) || !SafeVerify(suite, signature, payload, key.PublicKey))
                return "BAD_SIGNATURE";
        }
        return null;
    }

    /// <summary>Decodes base64url, the only encoding the protocol uses for keys and signatures.</summary>
    public static bool TryDecode(string? text, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(text) || !Base64Url.IsValid(text)) return false;
        bytes = Base64Url.DecodeFromChars(text);
        return true;
    }

    // A suite may throw on malformed lengths; a malformed signature is simply an invalid one (verify.ts safeVerify).
    private static bool SafeVerify(IStepUpSignatureSuite suite, byte[] signature, byte[] payload, byte[] publicKey)
    {
        try { return suite.Verify(signature, payload, publicKey); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
            or System.Security.Cryptography.CryptographicException) { return false; }
    }
}
