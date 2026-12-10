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

    /// <summary>Verifies <paramref name="signatures"/> over the stored <paramref name="requestCanonical"/> (<c>v1</c> and <c>v2</c>).</summary>
    public string? Verify(string requestCanonical, IReadOnlyList<EnrolledKey> enrolled,
        IReadOnlyCollection<string> requiredAlgorithms, IReadOnlyList<SignatureEntryDto> signatures, long nowSeconds,
        string? expectedAudience = null)
    {
        JsonNode? request;
        try { request = JsonNode.Parse(requestCanonical); }
        catch (System.Text.Json.JsonException) { return "CONTEXT_MISMATCH"; }

        var context = request?["context"]?.GetValue<string>();
        if (context is not (ApprovalEnvelope.Context or ApprovalEnvelope.ContextV2)) return "CONTEXT_MISMATCH";
        if (nowSeconds >= request!["expiresAt"]!.GetValue<long>()) return "EXPIRED";
        if (expectedAudience is not null && request["audience"]?.GetValue<string>() != expectedAudience) return "AUDIENCE_MISMATCH";
        var action = request["action"]!;
        if (ApprovalEnvelope.DigestDetail(action["detail"]!.DeepClone()) != action["digest"]!.GetValue<string>())
            return "DIGEST_MISMATCH";

        if ((context == ApprovalEnvelope.ContextV2 || request["keySetDigest"] is not null)
            && request["keySetDigest"]?.GetValue<string>() != ApprovalEnvelope.ComputeKeySetDigest(enrolled))
        {
            return "KEYSET_MISMATCH";
        }

        foreach (var algorithm in requiredAlgorithms)
            if (!enrolled.Any(key => key.Alg == algorithm)) return "POLICY_UNMET";

        var byKey = new Dictionary<string, SignatureEntryDto>(StringComparer.Ordinal);
        foreach (var entry in signatures)
            if (!byKey.TryAdd(entry.Alg + "/" + entry.KeyId, entry)) return "UNEXPECTED_SIGNATURE";
        foreach (var entry in signatures)
            if (!enrolled.Any(key => key.Alg == entry.Alg && key.KeyId == entry.KeyId)) return "UNEXPECTED_SIGNATURE";

        foreach (var key in enrolled)
        {
            if (!_suites.ContainsKey(key.Alg)) return "UNSUPPORTED_ALGORITHM";
            if (!byKey.ContainsKey(key.Alg + "/" + key.KeyId)) return "MISSING_SIGNATURE";
        }

        var ordered = enrolled
            .OrderBy(key => VerificationCostRank(key.Alg))
            .ThenBy(key => key.Alg, StringComparer.Ordinal)
            .ThenBy(key => key.KeyId, StringComparer.Ordinal);

        var payload = Encoding.UTF8.GetBytes(requestCanonical);
        foreach (var key in ordered)
        {
            var suite = _suites[key.Alg];
            var entry = byKey[key.Alg + "/" + key.KeyId];
            if (!TryDecode(entry.Sig, out var signature) || !SafeVerify(suite, signature, payload, key.PublicKey))
                return "BAD_SIGNATURE";
        }
        return null;
    }

    private static int VerificationCostRank(string algorithm) => algorithm switch
    {
        StepUpAlgorithms.Es256 => 0,
        StepUpAlgorithms.MlDsa65 => 1,
        "CURZI-8889-A" => 2,
        _ => 3,
    };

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
