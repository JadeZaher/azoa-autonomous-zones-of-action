// SPDX-License-Identifier: UNLICENSED

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Core.Webhooks;

namespace AZOA.WebAPI.Services.Notifications;

public interface IWebPushDeliveryService
{
    bool IsConfigured { get; }
    Task<WebPushSendResult> SendAsync(PushSubscriptionTarget subscription, WebPushNotificationPayload payload, CancellationToken ct);
}

/// <summary>
/// Zero-dependency RFC 8291 (<c>aes128gcm</c>) + RFC 8292 (VAPID ES256) Web Push sender
/// reusing <see cref="WebhookSsrfGuard"/> and connect-time IP pinning.
/// </summary>
public sealed class WebPushDeliveryService(
    WebPushOptions options,
    WebhookSsrfGuard ssrfGuard,
    IHttpClientFactory httpClients,
    TimeProvider clock,
    ILogger<WebPushDeliveryService> logger) : IWebPushDeliveryService
{
    private const int MaxPlaintextBytes = 3800;
    private const uint RecordSize = 4096;

    private static readonly byte[] InfoPrefix = Encoding.ASCII.GetBytes("WebPush: info\0");
    private static readonly byte[] CekInfo = Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0");
    private static readonly byte[] NonceInfo = Encoding.ASCII.GetBytes("Content-Encoding: nonce\0");

    public bool IsConfigured => options.IsConfigured;

    public async Task<WebPushSendResult> SendAsync(
        PushSubscriptionTarget subscription,
        WebPushNotificationPayload payload,
        CancellationToken ct)
    {
        if (!options.TryGetKeys(out var vapidPublic, out var vapidPrivate, out var vapidSubject))
            return new WebPushSendResult(false, ErrorCode: "webpush_not_configured");

        if (!ssrfGuard.IsAllowed(subscription.Endpoint, out _))
            return new WebPushSendResult(false, ErrorCode: "ssrf_blocked");

        if (!WebPushOptions.TryDecodeBase64Url(subscription.P256dh, out var userPublicKey) ||
            userPublicKey.Length != 65 || userPublicKey[0] != 0x04)
        {
            return new WebPushSendResult(false, PermanentGone: true, ErrorCode: "invalid_p256dh");
        }

        if (!WebPushOptions.TryDecodeBase64Url(subscription.Auth, out var authSecret) || authSecret.Length != 16)
            return new WebPushSendResult(false, PermanentGone: true, ErrorCode: "invalid_auth");

        var endpointUri = new Uri(subscription.Endpoint, UriKind.Absolute);
        var audience = $"{endpointUri.Scheme}://{endpointUri.Authority}";

        var jsonPayload = JsonSerializer.Serialize(new
        {
            title = payload.Title,
            body = payload.Body,
            url = payload.Url,
        });
        var plaintext = Encoding.UTF8.GetBytes(jsonPayload);
        if (plaintext.Length > MaxPlaintextBytes)
            return new WebPushSendResult(false, ErrorCode: "payload_too_large");

        byte[] ciphertext;
        try
        {
            ciphertext = EncryptPayload(plaintext, userPublicKey, authSecret);
        }
        catch (CryptographicException)
        {
            return new WebPushSendResult(false, PermanentGone: true, ErrorCode: "invalid_subscription_key");
        }

        var vapidJwt = CreateVapidJwt(audience, vapidSubject, vapidPublic, vapidPrivate, clock.GetUtcNow());
        var publicB64 = WebPushOptions.EncodeBase64Url(vapidPublic);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
            {
                Content = new ByteArrayContent(ciphertext),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.TryAddWithoutValidation("TTL", "2419200");
            request.Headers.TryAddWithoutValidation("Urgency", "normal");
            request.Headers.TryAddWithoutValidation("Authorization", $"vapid t={vapidJwt}, k={publicB64}");

            var client = httpClients.CreateClient(WebPushOptions.HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (response.IsSuccessStatusCode)
                return new WebPushSendResult(true, HttpStatus: (int)response.StatusCode);

            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.NotFound || response.StatusCode == HttpStatusCode.Gone)
                return new WebPushSendResult(false, PermanentGone: true, HttpStatus: status, ErrorCode: "subscription_gone");

            return new WebPushSendResult(false, HttpStatus: status, ErrorCode: $"http_{status}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            var code = ex is TaskCanceledException ? "timeout" : "transport";
            logger.LogWarning("Web Push delivery failed for subscription {SubId}: {Code}", subscription.SubscriptionId, code);
            return new WebPushSendResult(false, ErrorCode: code);
        }
    }

    public static string CreateVapidJwt(
        string audience,
        string subject,
        byte[] vapidPublic65,
        byte[] vapidPrivate32,
        DateTimeOffset now)
    {
        var headerJson = JsonSerializer.SerializeToUtf8Bytes(new { typ = "JWT", alg = "ES256" });
        var exp = now.AddHours(12).ToUnixTimeSeconds();
        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(new { aud = audience, exp, sub = subject });

        var headerB64 = WebPushOptions.EncodeBase64Url(headerJson);
        var payloadB64 = WebPushOptions.EncodeBase64Url(payloadJson);
        var signingInput = Encoding.ASCII.GetBytes($"{headerB64}.{payloadB64}");

        using var ecdsa = WebPushOptions.CreateVapidEcdsa(vapidPublic65, vapidPrivate32);
        var signature = ecdsa.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var sigB64 = WebPushOptions.EncodeBase64Url(signature);
        return $"{headerB64}.{payloadB64}.{sigB64}";
    }

    public static byte[] EncryptPayload(
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> uaPublicKey65,
        ReadOnlySpan<byte> authSecret16,
        ReadOnlySpan<byte> saltOverride = default)
    {
        var salt = saltOverride.IsEmpty ? RandomNumberGenerator.GetBytes(16) : saltOverride.ToArray();
        if (salt.Length != 16)
            throw new ArgumentException("Salt must be 16 bytes.", nameof(saltOverride));

        using var uaEcdh = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = uaPublicKey65.Slice(1, 32).ToArray(),
                Y = uaPublicKey65.Slice(33, 32).ToArray(),
            },
        });

        using var asEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var asParams = asEcdh.ExportParameters(false);
        var asPublic65 = new byte[65];
        asPublic65[0] = 0x04;
        Buffer.BlockCopy(asParams.Q.X!, 0, asPublic65, 1, 32);
        Buffer.BlockCopy(asParams.Q.Y!, 0, asPublic65, 33, 32);

        using var uaPubKey = uaEcdh.PublicKey;
        var sharedSecret = asEcdh.DeriveRawSecretAgreement(uaPubKey);

        var keyInfo = new byte[InfoPrefix.Length + 65 + 65];
        InfoPrefix.CopyTo(keyInfo, 0);
        uaPublicKey65.CopyTo(keyInfo.AsSpan(InfoPrefix.Length, 65));
        asPublic65.AsSpan().CopyTo(keyInfo.AsSpan(InfoPrefix.Length + 65, 65));

        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, authSecret16.ToArray(), keyInfo);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, CekInfo);
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, NonceInfo);

        var paddedPlaintext = new byte[plaintext.Length + 1];
        plaintext.CopyTo(paddedPlaintext);
        paddedPlaintext[^1] = 0x02;

        var encryptedBody = new byte[paddedPlaintext.Length];
        var tag = new byte[16];
        using (var aesGcm = new AesGcm(cek, 16))
        {
            aesGcm.Encrypt(nonce, paddedPlaintext, encryptedBody, tag);
        }

        // RFC 8188 / RFC 8291 aes128gcm header: salt(16) || rs(4) || idlen(1) || keyid(65)
        var result = new byte[16 + 4 + 1 + 65 + encryptedBody.Length + tag.Length];
        salt.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(16, 4), RecordSize);
        result[20] = 65;
        asPublic65.CopyTo(result, 21);
        encryptedBody.CopyTo(result, 86);
        tag.CopyTo(result, 86 + encryptedBody.Length);
        return result;
    }
}
