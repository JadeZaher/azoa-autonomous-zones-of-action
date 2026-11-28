// SPDX-License-Identifier: UNLICENSED

using System.Text;
using AZOA.WebAPI.Core.Webhooks;
using AZOA.WebAPI.Models.StepUp;
using AZOA.WebAPI.Services.Webhooks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;

namespace AZOA.WebAPI.Services.StepUp;

/// <summary>
/// Delivers <c>stepup.approval.decided</c> as a compact ES256 JWS (<c>typ: azoa-webhook+jwt</c>) signed by the
/// <c>webhook</c> key; receivers verify with the public JWKS and need no shared secret. Reuses the consent worker's
/// SSRF guard, named HTTP client and <see cref="WebhookOptions"/> cadence. See Services/StepUp/AGENTS.md §webhook.
/// </summary>
public sealed class StepUpWebhookWorker(IServiceScopeFactory scopeFactory, IHttpClientFactory httpClients,
    WebhookSsrfGuard guard, ILogger<StepUpWebhookWorker> logger, IOptions<WebhookOptions> configured,
    TimeProvider clock) : BackgroundService
{
    /// <summary>Attempts before a delivery is marked failed; the pollable approval status stays the truth.</summary>
    public const int MaximumAttempts = 6;

    private const string MediaType = "application/jwt";
    private const string TokenType = "azoa-webhook+jwt";

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = configured.Value;
        if (!options.Enabled) return;
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, options.StartupDelaySeconds)), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.PollSeconds)));
        do
        {
            try { await DeliverDueAsync(options, stoppingToken); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Worker boundary: one log line, then keep the loop alive for the next tick.
                logger.LogError(exception, "Step-up webhook delivery tick failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task DeliverDueAsync(WebhookOptions options, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IStepUpWebhookStore>();
        var oidc = scope.ServiceProvider.GetRequiredService<IStepUpOidcDirectory>();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(options.HttpTimeoutSeconds, 1, 120));
        var now = clock.GetUtcNow();
        // Lease outlives the HTTP timeout so a crashed holder is reclaimable but a live one is never doubled.
        var due = await store.ClaimDueAsync(now, timeout + TimeSpan.FromSeconds(30), Math.Clamp(options.BatchSize, 1, 1000), ct);
        foreach (var delivery in due)
        {
            var delivered = await SendAsync(delivery, oidc, timeout, ct);
            var (state, next) = delivered ? ("delivered", now)
                : delivery.Attempts >= MaximumAttempts ? ("failed", now)
                : ("pending", now + Backoff(options, delivery.Attempts));
            await store.CompleteAsync(delivery, state, next, ct);
        }
    }

    private async Task<bool> SendAsync(StepUpWebhookDelivery delivery, IStepUpOidcDirectory oidc, TimeSpan timeout, CancellationToken ct)
    {
        if (!guard.IsAllowed(delivery.Url, out _)) return false;
        var credentials = await oidc.GetWebhookCredentialsAsync(ct);
        var jws = new JsonWebTokenHandler().CreateToken(delivery.PayloadJson, credentials,
            new Dictionary<string, object> { ["typ"] = TokenType });

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var client = httpClients.CreateClient(WebhookOptions.HttpClientName);
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var request = new HttpRequestMessage(HttpMethod.Post, delivery.Url)
            { Content = new StringContent(jws, Encoding.ASCII, MediaType) };
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return false; }
        catch (HttpRequestException) { return false; }
    }

    private static TimeSpan Backoff(WebhookOptions options, long attempts)
    {
        var baseSeconds = Math.Clamp(options.BaseBackoffSeconds, 1, 86400);
        var maximumSeconds = Math.Clamp(options.MaxBackoffSeconds, baseSeconds, 86400);
        return TimeSpan.FromSeconds(Math.Min(maximumSeconds, baseSeconds * Math.Pow(2, Math.Clamp(attempts - 1, 0, 30))));
    }
}
