// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Core.Webhooks;
using AZOA.WebAPI.Services.Commerce.Registration;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Notifications;

/// <summary>
/// Dispatches signed, replay-resistant outbound partner webhook callbacks for commerce lifecycle events.
/// Fails closed (no-op) when the sub-product URL or per-sub-product HMAC secret is unset,
/// and never throws into Stripe webhook or refund execution paths.
/// </summary>
public sealed class CommercePartnerCallbackDispatcher(
    ICommerceMoneyStore store,
    IOptions<CommerceMoneyOptions> options,
    IHttpClientFactory httpClientFactory,
    WebhookSsrfGuard ssrfGuard,
    WebhookHmacSigner signer,
    ILogger<CommercePartnerCallbackDispatcher> logger,
    TimeProvider? clock = null) : ICommercePartnerCallbackDispatcher
{
    public const string HttpClientName = "CommercePartnerCallback";
    public const string SignatureHeader = "X-Azoa-Signature";
    public const string TimestampHeader = "X-Azoa-Timestamp";
    public const string IdempotencyHeader = "X-Azoa-Idempotency-Id";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task DispatchAsync(CommercePartnerCallbackEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        try
        {
            if (string.IsNullOrWhiteSpace(evt.SubProductId))
                return;

            if (!options.Value.PartnerWebhookSecrets.TryGetValue(evt.SubProductId, out var secret)
                || string.IsNullOrWhiteSpace(secret))
            {
                return;
            }

            var subProduct = await store.GetSubProductAsync(evt.SubProductId, ct);
            var webhookUrl = CommerceSubProductService.ReadCapabilities(subProduct).WebhookUrl;
            if (string.IsNullOrWhiteSpace(webhookUrl))
                return;

            if (!ssrfGuard.IsAllowed(webhookUrl, out var reason))
            {
                logger.LogWarning(
                    "Commerce partner webhook blocked by SSRF guard for sub-product {SubProductId}, event {EventType} ({IdempotencyId}): {Reason}",
                    evt.SubProductId, evt.EventType, evt.IdempotencyId, reason);
                return;
            }

            var timestampIso = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
            var body = JsonSerializer.Serialize(new
            {
                id = evt.IdempotencyId,
                type = evt.EventType,
                subProductId = evt.SubProductId,
                environment = evt.Environment,
                occurredAt = timestampIso,
                data = evt.Data,
            });
            var signature = signer.Sign(body, timestampIso, secret);

            using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation(SignatureHeader, signature);
            request.Headers.TryAddWithoutValidation(TimestampHeader, timestampIso);
            request.Headers.TryAddWithoutValidation(IdempotencyHeader, evt.IdempotencyId);

            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Commerce partner webhook returned {StatusCode} for sub-product {SubProductId}, event {EventType} ({IdempotencyId}).",
                    (int)response.StatusCode, evt.SubProductId, evt.EventType, evt.IdempotencyId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Commerce partner webhook delivery failed for sub-product {SubProductId}, event {EventType} ({IdempotencyId}).",
                evt.SubProductId, evt.EventType, evt.IdempotencyId);
        }
    }
}
