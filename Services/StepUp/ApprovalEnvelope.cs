// SPDX-License-Identifier: UNLICENSED

extern alias BCCrypto2;

using System.Text;
using System.Text.Json.Nodes;
using BCCrypto2::Org.BouncyCastle.Crypto.Digests;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>The approval request as built and stored by the node: canonical text, action digest, and optional v2 key-set digest.</summary>
public sealed record BuiltApproval(string Canonical, string Digest, string? KeySetDigest = null);

/// <summary>Builds <c>AZOA-APPROVE-v1</c> and <c>AZOA-APPROVE-v2</c> requests matching the authenticator protocol (<c>envelope.ts</c>).</summary>
public static class ApprovalEnvelope
{
    public const string Context = "AZOA-APPROVE-v1";
    public const string ContextV2 = "AZOA-APPROVE-v2";

    /// <summary>Signed tenant of an AZOA-level action that belongs to no tenant (device enrolment, a hold with no tenant).</summary>
    public const string PlatformTenant = "platform";

    /// <summary><c>"sha3-256:" + lowercase hex SHA3-256(bytes)</c>.</summary>
    public static string DigestBytes(byte[] bytes)
    {
        var sha3 = new Sha3Digest(256);
        sha3.BlockUpdate(bytes, 0, bytes.Length);
        var hash = new byte[sha3.GetDigestSize()];
        sha3.DoFinal(hash, 0);
        return "sha3-256:" + Convert.ToHexStringLower(hash);
    }

    /// <summary><c>"sha3-256:" + lowercase hex SHA3-256(UTF-8(canonicalJson(detail)))</c>.</summary>
    public static string DigestDetail(JsonNode detail)
        => DigestBytes(StepUpCanonicalJson.SerializeToBytes(detail));

    /// <summary>Deterministic SHA3-256 commitment over enrolled <c>{alg, keyId, pkDigest}</c> descriptors sorted by <c>(alg, keyId)</c>.</summary>
    public static string ComputeKeySetDigest(IReadOnlyList<EnrolledKey> enrolledKeys)
    {
        var descriptors = new JsonArray();
        foreach (var key in enrolledKeys.OrderBy(k => k.Alg, StringComparer.Ordinal).ThenBy(k => k.KeyId, StringComparer.Ordinal))
        {
            descriptors.Add(new JsonObject
            {
                ["alg"] = key.Alg,
                ["keyId"] = key.KeyId,
                ["pkDigest"] = DigestBytes(key.PublicKey),
            });
        }
        return DigestDetail(descriptors);
    }

    /// <summary>Builds a legacy <c>AZOA-APPROVE-v1</c> request; <paramref name="detail"/> is consumed (re-parented) by this call.</summary>
    public static BuiltApproval Build(string requestId, string issuer, string subject, string deviceId,
        string actionKind, string summary, JsonObject detail, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        var digest = DigestDetail(detail);
        var request = new JsonObject
        {
            ["context"] = Context,
            ["requestId"] = requestId,
            ["issuer"] = issuer,
            ["subject"] = subject,
            ["deviceId"] = deviceId,
            ["action"] = new JsonObject
            {
                ["kind"] = actionKind,
                ["summary"] = summary,
                ["detail"] = detail,
                ["digest"] = digest,
            },
            ["issuedAt"] = issuedAt.ToUnixTimeSeconds(),
            ["expiresAt"] = expiresAt.ToUnixTimeSeconds(),
        };
        return new BuiltApproval(StepUpCanonicalJson.Serialize(request), digest);
    }

    /// <summary>Builds a transcript-bound <c>AZOA-APPROVE-v2</c> request embedding <paramref name="keySetDigest"/> and optional <paramref name="audience"/>.</summary>
    public static BuiltApproval BuildV2(string requestId, string issuer, string subject, string deviceId, string keySetDigest,
        string actionKind, string summary, JsonObject detail, DateTimeOffset issuedAt, DateTimeOffset expiresAt, string? audience = null)
    {
        var digest = DigestDetail(detail);
        var request = new JsonObject
        {
            ["context"] = ContextV2,
            ["requestId"] = requestId,
            ["issuer"] = issuer,
            ["subject"] = subject,
            ["deviceId"] = deviceId,
            ["keySetDigest"] = keySetDigest,
            ["action"] = new JsonObject
            {
                ["kind"] = actionKind,
                ["summary"] = summary,
                ["detail"] = detail,
                ["digest"] = digest,
            },
            ["issuedAt"] = issuedAt.ToUnixTimeSeconds(),
            ["expiresAt"] = expiresAt.ToUnixTimeSeconds(),
        };
        if (!string.IsNullOrEmpty(audience))
            request["audience"] = audience;
        return new BuiltApproval(StepUpCanonicalJson.Serialize(request), digest, keySetDigest);
    }

    /// <summary>Detail = relying-party detail overlaid by the server-bound fields, which always win.</summary>
    public static JsonObject MergeDetail(JsonObject? relyingPartyDetail, string tenant, string resourceType, string resourceId,
        string? amountMinor, string? currency, JsonObject? extra = null)
    {
        var merged = new JsonObject();
        if (relyingPartyDetail is not null)
            foreach (var pair in relyingPartyDetail.ToArray())
            {
                relyingPartyDetail.Remove(pair.Key);
                merged[pair.Key] = pair.Value;
            }
        if (extra is not null)
            foreach (var pair in extra.ToArray())
            {
                extra.Remove(pair.Key);
                merged[pair.Key] = pair.Value;
            }
        // One Stripe platform account holds funds for many tenants, so the tenant is always signed (never RP-supplied).
        merged["tenant"] = tenant;
        merged["resourceType"] = resourceType;
        merged["resourceId"] = resourceId;
        if (amountMinor is not null) merged["amountMinor"] = amountMinor;
        if (currency is not null) merged["currency"] = currency;
        return merged;
    }

    /// <summary>First 16 hex characters of SHA-256 of the token; what the approving device displays.</summary>
    public static string TokenFingerprint(string token)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..16];
}
