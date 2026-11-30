// SPDX-License-Identifier: UNLICENSED

using System.Globalization;
using System.Net.Http.Headers;
using AZOA.WebAPI.Providers.Fiat;

namespace AZOA.WebAPI.Providers.Stripe.Commerce;

/// <summary>Commerce Stripe adapter; see <c>Providers/Stripe/Commerce/AGENTS.md</c>. Not registered anywhere yet.</summary>
public sealed class StripeCommerceGateway(IHttpClientFactory httpClientFactory, ILogger<StripeCommerceGateway> logger)
    : IStripeCommerceGateway
{
    public Task<StripeCommerceOutcome<StripeConnectedAccount>> CreateConnectedAccountAsync(
        StripeCredentials credentials, CommerceAccountRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new List<KeyValuePair<string, string>>(StripeConnectedAccountShape.Fields)
        {
            new("country", string.IsNullOrWhiteSpace(request.Country) ? "US" : request.Country.Trim().ToUpperInvariant()),
            new("metadata[azoa_user_id]", request.SubjectId),
            new("metadata[azoa_payout_claim]", request.ClaimId),
        };
        return SendAsync(credentials, HttpMethod.Post, "/v1/accounts", form, request.IdempotencyKey,
            "create connected account", StripeConnectGateway.ParseConnectedAccount, StripeRefusalReason.Rejected, ct);
    }

    public Task<StripeCommerceOutcome<StripeConnectedAccount>> GetConnectedAccountAsync(
        StripeCredentials credentials, string accountId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/accounts/" + Uri.EscapeDataString(accountId.Trim()), null, null,
            "read connected account", StripeConnectGateway.ParseConnectedAccount, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<StripeAccountLink>> CreateAccountLinkAsync(
        StripeCredentials credentials, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default)
        // No idempotency key: a link is a short-lived credential and each request must get a fresh one.
        => SendAsync(credentials, HttpMethod.Post, "/v1/account_links", new KeyValuePair<string, string>[]
            {
                new("account", accountId.Trim()), new("refresh_url", refreshUrl), new("return_url", returnUrl), new("type", "account_onboarding"),
            }, null, "create account link", StripeConnectGateway.ParseAccountLink, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<StripeTransfer>> CreateTransferAsync(
        StripeCredentials credentials, CommerceTransferRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new KeyValuePair<string, string>[]
        {
            new("amount", request.AmountMinorUnits.ToString(CultureInfo.InvariantCulture)),
            new("currency", request.Currency.ToLowerInvariant()),
            new("destination", request.ConnectedAccountId.Trim()),
            new("metadata[azoa_intent_id]", request.IntentId),
            new("transfer_group", request.TransferGroup),
        };
        return SendAsync(credentials, HttpMethod.Post, "/v1/transfers", form, request.IdempotencyKey,
            "create transfer", StripeConnectGateway.ParseTransfer, StripeRefusalReason.PlatformBalanceInsufficient, ct);
    }

    public Task<StripeCommerceOutcome<StripeTransfer>> GetTransferAsync(
        StripeCredentials credentials, string transferId, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/transfers/" + Uri.EscapeDataString(transferId.Trim()), null, null,
            "read transfer", StripeConnectGateway.ParseTransfer, StripeRefusalReason.PlatformBalanceInsufficient, ct);

    public Task<StripeCommerceOutcome<StripeTransferList>> ListTransfersByGroupAsync(
        StripeCredentials credentials, string transferGroup, CancellationToken ct = default)
        => SendAsync(credentials, HttpMethod.Get, "/v1/transfers?limit=100&transfer_group=" + Uri.EscapeDataString(transferGroup.Trim()),
            null, null, "list transfers", StripeConnectGateway.ParseTransferList, StripeRefusalReason.Rejected, ct);

    public Task<StripeCommerceOutcome<StripeTransferReversal>> ReverseTransferAsync(
        StripeCredentials credentials, CommerceReversalRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var form = new KeyValuePair<string, string>[]
        {
            new("amount", request.AmountMinorUnits.ToString(CultureInfo.InvariantCulture)),
            new("metadata[azoa_intent_id]", request.IntentId),
        };
        return SendAsync(credentials, HttpMethod.Post, "/v1/transfers/" + Uri.EscapeDataString(request.TransferId) + "/reversals", form,
            request.IdempotencyKey, "reverse transfer", StripeTransferReversal.Parse, StripeRefusalReason.ConnectedBalanceInsufficient, ct);
    }

    /// <summary>
    /// Definite vs ambiguous (AGENTS.md section outcome-classification): only a 4xx other than 408/409/429 is final.
    /// Anything that leaves open whether Stripe applied the request (5xx, 408, 409, 429, idempotency_error) is ambiguous.
    /// </summary>
    public static StripeCommerceOutcome<T> Classify<T>(int status, string body, StripeRefusalReason insufficientBalanceMeans) where T : class
    {
        var detail = StripeErrorDetail.Read(body);
        if (status >= 500)
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.ServerError, detail);
        if (status == 408)
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.Timeout, detail);
        if (status == 409)
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.KeyInFlight, detail);
        if (status == 429)
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.RateLimited, detail);
        if (detail.Type == "idempotency_error")
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.IdempotencyConflict, detail);
        if (detail.Code is "balance_insufficient" or "insufficient_funds")
            return StripeCommerceOutcome<T>.Refused(insufficientBalanceMeans, detail);
        return StripeCommerceOutcome<T>.Refused(status == 404 ? StripeRefusalReason.NotFound : StripeRefusalReason.Rejected, detail);
    }

    private async Task<StripeCommerceOutcome<T>> SendAsync<T>(
        StripeCredentials credentials, HttpMethod method, string path, IReadOnlyCollection<KeyValuePair<string, string>>? form,
        string? idempotencyKey, string attemptedAction, Func<string, T?> parse, StripeRefusalReason insufficientBalanceMeans,
        CancellationToken ct) where T : class
    {
        // Every create is brand-stamped at this one chokepoint (StripeBrandStamp); the stamp is deterministic, so a replay sends identical bytes.
        form = StripeBrandStamp.Apply(method, path, form, credentials.StampBrand);
        try
        {
            using var message = new HttpRequestMessage(method, credentials.ApiBaseUrl.TrimEnd('/') + path);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.SecretKey);
            message.Headers.TryAddWithoutValidation("Stripe-Version", StripeGateway.ApiVersion);
            if (!string.IsNullOrWhiteSpace(idempotencyKey))
                message.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
            if (form is not null)
                message.Content = new FormUrlEncodedContent(form);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutSource.CancelAfter(credentials.Timeout <= TimeSpan.Zero ? TimeSpan.FromSeconds(30) : credentials.Timeout);

            using var response = await httpClientFactory.CreateClient(StripeGateway.HttpClientName).SendAsync(message, timeoutSource.Token);
            var body = await response.Content.ReadAsStringAsync(timeoutSource.Token);

            if (!response.IsSuccessStatusCode)
            {
                var refused = Classify<T>((int)response.StatusCode, body, insufficientBalanceMeans);
                logger.LogWarning("Stripe answered {Status} to {Action}: {Kind} (code={Code})",
                    (int)response.StatusCode, attemptedAction, refused.Kind, refused.Detail.Code);
                return refused;
            }

            return parse(body) is { } value
                ? StripeCommerceOutcome<T>.Success(value)
                : StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.UnreadableResponse);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Stripe timed out on {Action}; outcome unknown", attemptedAction);
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.Timeout);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("Stripe connection failed on {Action}; outcome unknown", attemptedAction);
            return StripeCommerceOutcome<T>.Unknown(StripeAmbiguity.ConnectionFailure);
        }
    }
}
