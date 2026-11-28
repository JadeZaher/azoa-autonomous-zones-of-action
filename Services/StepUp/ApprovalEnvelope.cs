// SPDX-License-Identifier: UNLICENSED

extern alias BCCrypto2;

using System.Text;
using System.Text.Json.Nodes;
using BCCrypto2::Org.BouncyCastle.Crypto.Digests;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>The approval request as built and stored by the node: canonical text plus its action digest.</summary>
public sealed record BuiltApproval(string Canonical, string Digest);

/// <summary>Builds <c>AZOA-APPROVE-v1</c> requests exactly as the authenticator protocol (envelope.ts) defines them.</summary>
public static class ApprovalEnvelope
{
    public const string Context = "AZOA-APPROVE-v1";

    /// <summary>Signed tenant of an AZOA-level action that belongs to no tenant (device enrolment, a hold with no tenant).</summary>
    public const string PlatformTenant = "platform";

    /// <summary><c>"sha3-256:" + lowercase hex SHA3-256(UTF-8(canonicalJson(detail)))</c>.</summary>
    public static string DigestDetail(JsonNode detail)
    {
        var bytes = StepUpCanonicalJson.SerializeToBytes(detail);
        var sha3 = new Sha3Digest(256);
        sha3.BlockUpdate(bytes, 0, bytes.Length);
        var hash = new byte[sha3.GetDigestSize()];
        sha3.DoFinal(hash, 0);
        return "sha3-256:" + Convert.ToHexStringLower(hash);
    }

    /// <summary>Builds the request; <paramref name="detail"/> is consumed (re-parented) by this call.</summary>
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
