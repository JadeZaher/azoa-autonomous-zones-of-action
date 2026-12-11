// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;

namespace AZOA.WebAPI.Services.Notifications;

/// <summary>VAPID configuration for Web Push delivery (<c>WebPush:*</c>).</summary>
public sealed class WebPushOptions
{
    public const string SectionName = "WebPush";
    public const string HttpClientName = "azoa-webpush";

    public string? VapidPublicKey { get; init; }
    public string? VapidPrivateKey { get; init; }
    public string? VapidSubject { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    public bool IsConfigured => TryGetKeys(out _, out _, out _);

    public static WebPushOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        return new WebPushOptions
        {
            VapidPublicKey = Blank(section["VapidPublicKey"]),
            VapidPrivateKey = Blank(section["VapidPrivateKey"]),
            VapidSubject = Blank(section["VapidSubject"]),
            Timeout = TimeSpan.FromSeconds(Math.Clamp(section.GetValue<int?>("TimeoutSeconds") ?? 10, 1, 30)),
        };
    }

    /// <summary>Validates VAPID subject + P-256 keypair and extracts raw 65-byte uncompressed public point + 32-byte private scalar.</summary>
    public bool TryGetKeys(out byte[] publicKeyBytes, out byte[] privateKeyBytes, out string subject)
    {
        publicKeyBytes = [];
        privateKeyBytes = [];
        subject = string.Empty;

        if (string.IsNullOrWhiteSpace(VapidPublicKey) ||
            string.IsNullOrWhiteSpace(VapidPrivateKey) ||
            string.IsNullOrWhiteSpace(VapidSubject))
        {
            return false;
        }

        var trimmedSubject = VapidSubject.Trim();
        if (!trimmedSubject.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) &&
            !trimmedSubject.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TryDecodeBase64Url(VapidPublicKey, out var pub) || pub.Length != 65 || pub[0] != 0x04)
            return false;

        if (!TryDecodeBase64Url(VapidPrivateKey, out var priv) || priv.Length != 32)
            return false;

        try
        {
            using var ecdsa = CreateVapidEcdsa(pub, priv);
            _ = ecdsa.ExportParameters(false);
        }
        catch (CryptographicException)
        {
            return false;
        }

        publicKeyBytes = pub;
        privateKeyBytes = priv;
        subject = trimmedSubject;
        return true;
    }

    public static ECDsa CreateVapidEcdsa(byte[] publicKey65, byte[] privateKey32)
    {
        var ecParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = publicKey65.AsSpan(1, 32).ToArray(),
                Y = publicKey65.AsSpan(33, 32).ToArray(),
            },
            D = privateKey32.ToArray(),
        };
        return ECDsa.Create(ecParams);
    }

    public static string EncodeBase64Url(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool TryDecodeBase64Url(string? input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(input)) return false;
        var trimmed = input.Trim();
        var base64 = trimmed.Replace('-', '+').Replace('_', '/');
        var mod = base64.Length % 4;
        if (mod == 1) return false;
        if (mod == 2) base64 += "==";
        else if (mod == 3) base64 += "=";
        try
        {
            bytes = Convert.FromBase64String(base64);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
