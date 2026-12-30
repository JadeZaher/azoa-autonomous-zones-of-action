// SPDX-License-Identifier: UNLICENSED

using System.Text;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Webhooks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AZOA.WebAPI.Controllers;

/// <summary>
/// Inbound commerce broker webhook endpoints (<c>account</c> and <c>connect</c>).
/// Signature-authenticated, rate-limited with the existing webhook policy, capped at 256 KB,
/// and returns a fixed constant acknowledgement body on every handled path.
/// </summary>
[ApiController]
[Route("api/commerce/webhooks/stripe")]
[AllowAnonymous]
[EnableRateLimiting("fiat-webhook")]
public sealed class CommerceWebhookController : ControllerBase
{
    /// <summary>Maximum accepted raw body size in bytes.</summary>
    public const int MaxBodyBytes = 256 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly CommerceWebhookService _webhookService;
    private readonly ILogger<CommerceWebhookController> _logger;

    public CommerceWebhookController(
        CommerceWebhookService webhookService,
        ILogger<CommerceWebhookController> logger)
    {
        _webhookService = webhookService;
        _logger = logger;
    }

    /// <summary>Accepts one signed account-scoped broker webhook event.</summary>
    [HttpPost("{environment}/account")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Account(string environment, CancellationToken ct) =>
        ReceiveAsync(environment, CommerceBrokerEndpoint.Account, ct);

    /// <summary>Accepts one signed Connect-scoped broker webhook event.</summary>
    [HttpPost("{environment}/connect")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Connect(string environment, CancellationToken ct) =>
        ReceiveAsync(environment, CommerceBrokerEndpoint.Connect, ct);

    private async Task<IActionResult> ReceiveAsync(string environment, CommerceBrokerEndpoint endpoint, CancellationToken ct)
    {
        if (environment is not ("test" or "live"))
            return NotFound();

        var rawBody = await ReadBoundedBodyAsync(ct);
        if (rawBody is null)
            return BadRequest(Acknowledgement());

        var signatureHeader = Request.Headers[StripeWebhookSignature.HeaderName].ToString();
        var outcome = await _webhookService.HandleAsync(environment, endpoint, rawBody, signatureHeader, ct);

        var statusCode = outcome.Disposition switch
        {
            CommerceWebhookDisposition.Processed or CommerceWebhookDisposition.DuplicateProcessed => StatusCodes.Status200OK,
            CommerceWebhookDisposition.IgnoredWrongMode
                or CommerceWebhookDisposition.QuarantinedForeign
                or CommerceWebhookDisposition.Ignored => StatusCodes.Status202Accepted,
            CommerceWebhookDisposition.InvalidSignature or CommerceWebhookDisposition.BadRequest => StatusCodes.Status400BadRequest,
            CommerceWebhookDisposition.SecretsNotConfigured or CommerceWebhookDisposition.RetryableError => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status500InternalServerError,
        };

        return StatusCode(statusCode, Acknowledgement());
    }

    private static AZOAResult<string> Acknowledgement() =>
        AZOAResult<string>.Success("accepted", "Accepted.");

    private async Task<string?> ReadBoundedBodyAsync(CancellationToken ct)
    {
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            var total = 0;

            while (true)
            {
                var remaining = MaxBodyBytes + 1 - total;
                var toRead = Math.Min(chunk.Length, remaining);
                var read = await Request.Body.ReadAsync(chunk.AsMemory(0, toRead), ct);
                if (read == 0)
                    break;

                total += read;
                if (total > MaxBodyBytes)
                    return null;

                buffer.Write(chunk, 0, read);
            }

            if (total == 0)
                return null;

            return StrictUtf8.GetString(buffer.GetBuffer(), 0, total);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "An inbound commerce webhook body could not be read.");
            return null;
        }
    }
}
