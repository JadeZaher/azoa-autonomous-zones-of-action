// SPDX-License-Identifier: UNLICENSED

using System.Buffers.Binary;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Webhooks;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Services.Auth;
using AZOA.WebAPI.Services.Notifications;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Notifications;

public sealed class WebPushDeliveryTests
{
    private static (string PublicB64, string PrivateB64, byte[] PublicBytes, byte[] PrivateBytes) GenerateVapidKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdsa.ExportParameters(true);
        var pub = new byte[65];
        pub[0] = 0x04;
        Buffer.BlockCopy(p.Q.X!, 0, pub, 1, 32);
        Buffer.BlockCopy(p.Q.Y!, 0, pub, 33, 32);
        return (WebPushOptions.EncodeBase64Url(pub), WebPushOptions.EncodeBase64Url(p.D!), pub, p.D!);
    }

    private static string DecryptAes128Gcm(byte[] encrypted, ECParameters uaPrivate, ReadOnlySpan<byte> authSecret16)
    {
        encrypted.Length.Should().BeGreaterThan(86 + 16);
        var salt = encrypted.AsSpan(0, 16);
        var rs = BinaryPrimitives.ReadUInt32BigEndian(encrypted.AsSpan(16, 4));
        rs.Should().Be(4096);
        encrypted[20].Should().Be(65);
        var asPub = encrypted.AsSpan(21, 65).ToArray();
        var bodyAndTag = encrypted.AsSpan(86);
        var ciphertext = bodyAndTag[..^16].ToArray();
        var tag = bodyAndTag[^16..].ToArray();

        var uaPub = new byte[65];
        uaPub[0] = 0x04;
        Buffer.BlockCopy(uaPrivate.Q.X!, 0, uaPub, 1, 32);
        Buffer.BlockCopy(uaPrivate.Q.Y!, 0, uaPub, 33, 32);

        using var uaEcdh = ECDiffieHellman.Create(uaPrivate);
        using var asEcdh = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = asPub[1..33], Y = asPub[33..65] },
        });
        using var asPublicKey = asEcdh.PublicKey;
        var shared = uaEcdh.DeriveRawSecretAgreement(asPublicKey);

        var infoPrefix = Encoding.ASCII.GetBytes("WebPush: info\0");
        var keyInfo = new byte[infoPrefix.Length + 65 + 65];
        infoPrefix.CopyTo(keyInfo, 0);
        uaPub.CopyTo(keyInfo.AsSpan(infoPrefix.Length, 65));
        asPub.CopyTo(keyInfo.AsSpan(infoPrefix.Length + 65, 65));

        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, authSecret16.ToArray(), keyInfo);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt.ToArray(), Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt.ToArray(), Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

        var plaintextPadded = new byte[ciphertext.Length];
        using var aes = new AesGcm(cek, 16);
        aes.Decrypt(nonce, ciphertext, tag, plaintextPadded);

        plaintextPadded[^1].Should().Be(0x02);
        return Encoding.UTF8.GetString(plaintextPadded.AsSpan(0, plaintextPadded.Length - 1));
    }

    [Fact]
    public void EncryptPayload_and_CreateVapidJwt_round_trip_with_independent_receiver_crypto()
    {
        var (pubB64, privB64, pubBytes, privBytes) = GenerateVapidKeyPair();
        using var uaEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var uaParams = uaEcdh.ExportParameters(true);
        var uaPub = new byte[65];
        uaPub[0] = 0x04;
        Buffer.BlockCopy(uaParams.Q.X!, 0, uaPub, 1, 32);
        Buffer.BlockCopy(uaParams.Q.Y!, 0, uaPub, 33, 32);
        var auth = RandomNumberGenerator.GetBytes(16);

        var payloadJson = JsonSerializer.Serialize(new { title = "Security Alert", body = "New device added", url = "/settings" });
        var encrypted = WebPushDeliveryService.EncryptPayload(Encoding.UTF8.GetBytes(payloadJson), uaPub, auth);
        var decrypted = DecryptAes128Gcm(encrypted, uaParams, auth);
        decrypted.Should().Be(payloadJson);

        var jwt = WebPushDeliveryService.CreateVapidJwt(
            "https://fcm.googleapis.com",
            "mailto:no-reply@mail.azoa.ardanova.com",
            pubBytes,
            privBytes,
            DateTimeOffset.Parse("2026-12-11T12:00:00Z"));
        var parts = jwt.Split('.');
        parts.Should().HaveCount(3);
        WebPushOptions.TryDecodeBase64Url(parts[2], out var sig).Should().BeTrue();
        using var verifier = WebPushOptions.CreateVapidEcdsa(pubBytes, privBytes);
        verifier.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            .Should().BeTrue();
    }

    [Fact]
    public async Task SendAsync_blocks_ssrf_and_flags_410_gone_for_pruning()
    {
        var (pubB64, privB64, _, _) = GenerateVapidKeyPair();
        var options = new WebPushOptions
        {
            VapidPublicKey = pubB64,
            VapidPrivateKey = privB64,
            VapidSubject = "mailto:no-reply@mail.azoa.ardanova.com",
        };
        var guard = new WebhookSsrfGuard();
        guard.UseResolver(host => host == "push.example.com" ? [IPAddress.Parse("93.184.216.34")] : [IPAddress.Loopback]);

        string? seenContentEncoding = null;
        var handler = new StubHttpHandler(req =>
        {
            seenContentEncoding = req.Content?.Headers.ContentEncoding.FirstOrDefault();
            return new HttpResponseMessage(HttpStatusCode.Gone);
        });
        var factory = new StubHttpClientFactory(new HttpClient(handler));
        var service = new WebPushDeliveryService(options, guard, factory, TimeProvider.System, NullLogger<WebPushDeliveryService>.Instance);

        using var uaEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var uaParams = uaEcdh.ExportParameters(false);
        var uaPub = new byte[65];
        uaPub[0] = 0x04;
        Buffer.BlockCopy(uaParams.Q.X!, 0, uaPub, 1, 32);
        Buffer.BlockCopy(uaParams.Q.Y!, 0, uaPub, 33, 32);
        var p256dh = WebPushOptions.EncodeBase64Url(uaPub);
        var auth = WebPushOptions.EncodeBase64Url(RandomNumberGenerator.GetBytes(16));

        var blockedHttp = await service.SendAsync(
            new PushSubscriptionTarget("sub1", "u1", "http://push.example.com/1", p256dh, auth),
            new WebPushNotificationPayload("T", "B"),
            CancellationToken.None);
        blockedHttp.Succeeded.Should().BeFalse();
        blockedHttp.ErrorCode.Should().Be("ssrf_blocked");
        handler.CallCount.Should().Be(0);

        var gone = await service.SendAsync(
            new PushSubscriptionTarget("sub1", "u1", "https://push.example.com/1", p256dh, auth),
            new WebPushNotificationPayload("T", "B"),
            CancellationToken.None);
        gone.Succeeded.Should().BeFalse();
        gone.PermanentGone.Should().BeTrue();
        gone.HttpStatus.Should().Be(410);
        seenContentEncoding.Should().Be("aes128gcm");
        handler.CallCount.Should().Be(1);
    }

    [Fact]
    public void QuietHoursEvaluator_handles_midnight_wraparound_cleanly()
    {
        QuietHoursEvaluator.IsWithinQuietHours(22, 7, DateTimeOffset.Parse("2026-12-11T23:30:00Z")).Should().BeTrue();
        QuietHoursEvaluator.IsWithinQuietHours(22, 7, DateTimeOffset.Parse("2026-12-11T03:00:00Z")).Should().BeTrue();
        QuietHoursEvaluator.IsWithinQuietHours(22, 7, DateTimeOffset.Parse("2026-12-11T12:00:00Z")).Should().BeFalse();
    }

    [Fact]
    public async Task NotificationChannelsController_masks_secrets_and_validates_inputs()
    {
        var userId = Guid.NewGuid();
        var (pubB64, privB64, _, _) = GenerateVapidKeyPair();
        var options = new WebPushOptions
        {
            VapidPublicKey = pubB64,
            VapidPrivateKey = privB64,
            VapidSubject = "mailto:no-reply@mail.azoa.ardanova.com",
        };
        var store = new InMemoryNotificationChannelStore();
        await store.UpsertPushSubscriptionAsync(
            userId,
            "https://push.example.com/fcm/send/super-secret-capability-token-xyz",
            WebPushOptions.EncodeBase64Url(new byte[65].Select((_, i) => i == 0 ? (byte)0x04 : (byte)1).ToArray()),
            WebPushOptions.EncodeBase64Url(new byte[16]),
            "Mozilla/5.0",
            CancellationToken.None);

        var guard = new WebhookSsrfGuard();
        guard.UseResolver(_ => [IPAddress.Parse("93.184.216.34")]);

        var fanout = new MemberNotificationFanoutService(
            store,
            new StubWebPushDeliveryService(configured: true),
            TimeProvider.System,
            NullLogger<MemberNotificationFanoutService>.Instance);

        var controller = new NotificationChannelsController(
            store,
            fanout,
            new StubEmailSender(),
            options,
            guard)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([
                        new Claim("sub", userId.ToString("N")),
                    ], "test")),
                },
            },
        };

        var getRes = await controller.Get(CancellationToken.None) as OkObjectResult;
        getRes.Should().NotBeNull();
        var payload = getRes!.Value.Should().BeOfType<NotificationChannelsStateResponse>().Subject;
        payload.PushSubscriptions.Should().HaveCount(1);
        payload.PushSubscriptions[0].EndpointHost.Should().Be("push.example.com");
        payload.PushSubscriptions[0].EndpointPreview.Should().NotContain("super-secret-capability-token");

        var badQuiet = await controller.UpdatePreferences(new UpdateNotificationPreferencesRequest(QuietHoursStartUtc: 22), CancellationToken.None);
        badQuiet.Should().BeOfType<BadRequestObjectResult>();

        var badSub = await controller.RegisterPushSubscription(
            new RegisterPushSubscriptionRequest("http://push.example.com/insecure", "short", "short"),
            CancellationToken.None);
        badSub.Should().BeOfType<BadRequestObjectResult>();

        var missingDelete = await controller.DeletePushSubscription("not-owned-id", CancellationToken.None);
        missingDelete.Should().BeOfType<NotFoundObjectResult>();

        var unsubRes = await controller.UnsubscribeByEndpoint(
            new UnsubscribePushSubscriptionRequest("https://push.example.com/fcm/send/super-secret-capability-token-xyz"),
            CancellationToken.None) as OkObjectResult;
        unsubRes.Should().NotBeNull();
        (await store.ListPushSubscriptionsAsync(userId, CancellationToken.None)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/abc", true)]
    [InlineData("https://web.push.apple.com/abc", true)]
    [InlineData("https://us-east-1.push.apple.com/abc", true)]
    [InlineData("https://par02p.notify.windows.com/w/?token=abc", true)]
    [InlineData("https://push.example.com/fcm/send/abc", false)]
    [InlineData("https://fcm.googleapis.com.evil.example/abc", false)]
    [InlineData("https://evilpush.apple.com.example/abc", false)]
    [InlineData("https://push.apple.com/abc", false)]
    [InlineData("http://fcm.googleapis.com/fcm/send/abc", false)]
    public void Push_endpoint_host_must_be_a_real_web_push_service(string endpoint, bool allowed)
        => NotificationChannelsController.IsKnownPushServiceHost(endpoint).Should().Be(allowed);

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(handler(request));
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubEmailSender : IOutboundEmailSender
    {
        public string Prepare(AZOA.WebAPI.Models.MemberHandoffDelivery message) => string.Empty;
        public AZOA.WebAPI.Models.MemberHandoffDelivery Read(string protectedMessage) => throw new NotSupportedException();
        public bool SendsMail => true;
        public string ProviderName => "resend";
        public Task<EmailDispatchResult> SendAsync(OutboundEmail email, CancellationToken ct)
            => Task.FromResult(new EmailDispatchResult(EmailDispatchStatus.Sent, ProviderName));
    }

    private sealed class StubWebPushDeliveryService(bool configured) : IWebPushDeliveryService
    {
        public bool IsConfigured => configured;
        public Task<WebPushSendResult> SendAsync(PushSubscriptionTarget subscription, WebPushNotificationPayload payload, CancellationToken ct)
            => Task.FromResult(new WebPushSendResult(true, HttpStatus: 201));
    }

    internal sealed class InMemoryNotificationChannelStore : INotificationChannelStore
    {
        private readonly Dictionary<string, UserNotificationPreference> _prefs = new();
        private readonly Dictionary<string, PushSubscriptionRecord> _subs = new();

        public Task<UserNotificationPreference> GetPreferencesAsync(Guid userId, CancellationToken ct = default)
        {
            var key = userId.ToString("N");
            return Task.FromResult(_prefs.TryGetValue(key, out var found)
                ? found
                : new UserNotificationPreference { Id = key, UserId = key, UpdatedAt = DateTimeOffset.UtcNow });
        }

        public Task<UserNotificationPreference> UpsertPreferencesAsync(UserNotificationPreference preferences, CancellationToken ct = default)
        {
            _prefs[preferences.UserId] = preferences;
            return Task.FromResult(preferences);
        }

        public Task<IReadOnlyList<PushSubscriptionRecord>> ListPushSubscriptionsAsync(Guid userId, CancellationToken ct = default)
        {
            var key = userId.ToString("N");
            return Task.FromResult<IReadOnlyList<PushSubscriptionRecord>>(_subs.Values.Where(s => s.UserId == key).ToList());
        }

        public Task<PushSubscriptionRecord> UpsertPushSubscriptionAsync(Guid userId, string endpoint, string p256dh, string auth, string? userAgent, CancellationToken ct = default)
        {
            var key = userId.ToString("N");
            var id = global::AZOA.WebAPI.Providers.Stores.Surreal.SurrealNotificationChannelStore.ComputeSubscriptionId(key, endpoint);
            var rec = new PushSubscriptionRecord
            {
                Id = id, UserId = key, Endpoint = endpoint, P256dh = p256dh, Auth = auth, UserAgent = userAgent,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            };
            _subs[id] = rec;
            return Task.FromResult(rec);
        }

        public Task<bool> DeletePushSubscriptionAsync(Guid userId, string subscriptionId, CancellationToken ct = default)
        {
            var key = userId.ToString("N");
            if (_subs.TryGetValue(subscriptionId, out var rec) && rec.UserId == key)
            {
                _subs.Remove(subscriptionId);
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }

        public Task DeleteExpiredSubscriptionAsync(string userId, string subscriptionId, CancellationToken ct = default)
        {
            if (_subs.TryGetValue(subscriptionId, out var rec) && rec.UserId == userId)
                _subs.Remove(subscriptionId);
            return Task.CompletedTask;
        }

        public Task MarkPushSuccessAsync(string userId, string subscriptionId, DateTimeOffset at, CancellationToken ct = default)
        {
            if (_subs.TryGetValue(subscriptionId, out var rec) && rec.UserId == userId) rec.LastSuccessAt = at;
            return Task.CompletedTask;
        }

        public Task MarkPushFailureAsync(string userId, string subscriptionId, DateTimeOffset at, CancellationToken ct = default)
        {
            if (_subs.TryGetValue(subscriptionId, out var rec) && rec.UserId == userId) { rec.LastFailureAt = at; rec.FailureCount++; }
            return Task.CompletedTask;
        }
    }
}
