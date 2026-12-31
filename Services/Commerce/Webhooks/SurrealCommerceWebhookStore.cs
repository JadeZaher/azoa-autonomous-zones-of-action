// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using SurrealForge.Client;
using SurrealForge.Client.Idempotency;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Services.Commerce.Webhooks;

/// <summary>SurrealDB implementation of <see cref="ICommerceWebhookStore"/> over <c>commerce_webhook_event</c>, <c>commerce_payment_claim</c>, <c>commerce_payment</c>, <c>commerce_hold</c>, and <c>commerce_subscription</c>.</summary>
public sealed class SurrealCommerceWebhookStore(ISurrealExecutor executor) : ICommerceWebhookStore
{
    private const string FindByInboxKeyStatement =
        "SELECT * FROM commerce_webhook_event WHERE environment = $_env AND stripe_account_id = $_acct AND stripe_event_id = $_eid LIMIT 1";

    private const string ClaimBySessionStatement =
        "SELECT VALUE stripe_checkout_session_id FROM commerce_payment_claim WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_checkout_session_id = $_cs LIMIT 1";

    private const string SubscriptionBySessionStatement =
        "SELECT VALUE stripe_checkout_session_id FROM commerce_subscription WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_checkout_session_id = $_cs LIMIT 1";

    private const string PaymentByIntentStatement =
        "SELECT VALUE stripe_payment_intent_id FROM commerce_payment WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_payment_intent_id = $_pi LIMIT 1";

    private const string ClaimByIntentStatement =
        "SELECT VALUE stripe_payment_intent_id FROM commerce_payment_claim WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND stripe_payment_intent_id = $_pi LIMIT 1";

    private const string HoldByIntentStatement =
        "SELECT VALUE payment_intent_id FROM commerce_hold WHERE environment = $_env "
        + "AND stripe_account_id = $_acct AND payment_intent_id = $_pi LIMIT 1";

    /// <summary>Deterministic record key for one inbox entry.</summary>
    public static string RecordIdFor(string environment, string stripeAccountId, string stripeEventId)
    {
        var canonical = $"{environment.Trim().ToLowerInvariant()}|{stripeAccountId.Trim()}|{stripeEventId.Trim()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <inheritdoc />
    public async Task<AZOAResult<CommerceWebhookAdmission>> AdmitAsync(CommerceWebhookEvent candidate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (string.IsNullOrWhiteSpace(candidate.Environment)
            || string.IsNullOrWhiteSpace(candidate.StripeAccountId)
            || string.IsNullOrWhiteSpace(candidate.StripeEventId))
        {
            return AZOAResult<CommerceWebhookAdmission>.Failure("Environment, account id and event id are required.");
        }

        if (string.IsNullOrWhiteSpace(candidate.Id))
            candidate.Id = RecordIdFor(candidate.Environment, candidate.StripeAccountId, candidate.StripeEventId);

        try
        {
            var response = await executor.ExecuteAsync(SurrealWriter.Create(candidate), ct);
            response.EnsureAllOk();
            return AZOAResult<CommerceWebhookAdmission>.Success(new(response.GetValues<CommerceWebhookEvent>(0).Single(), true));
        }
        catch (SurrealStatementException exception) when (SurrealIdempotencyLedger.IsUniqueViolation(exception.Message))
        {
            var existing = await executor.QuerySingleAsync<CommerceWebhookEvent>(SurrealQuery<CommerceWebhookEvent>.Key(candidate.Id), ct)
                ?? await FindByInboxKeyAsync(candidate.Environment, candidate.StripeAccountId, candidate.StripeEventId, ct);
            if (existing is null)
                return AZOAResult<CommerceWebhookAdmission>.Failure("Commerce webhook row conflicted on insert but could not be re-read.");
            return AZOAResult<CommerceWebhookAdmission>.Success(new(existing, false));
        }
        catch (Exception ex)
        {
            return new AZOAResult<CommerceWebhookAdmission>().CaptureException(ex, "Commerce webhook admission failed.");
        }
    }

    /// <inheritdoc />
    public async Task<AZOAResult<CommerceWebhookEvent>> UpdateStatusAsync(string recordId, string status, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(recordId))
            return AZOAResult<CommerceWebhookEvent>.Failure("A commerce webhook record id is required.");
        if (!CommerceWebhookStatuses.IsValid(status))
            return AZOAResult<CommerceWebhookEvent>.Failure("An invalid commerce webhook status was supplied.");

        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var existing = await executor.QuerySingleAsync<CommerceWebhookEvent>(SurrealQuery<CommerceWebhookEvent>.Key(recordId), ct);
                if (existing is null)
                    return AZOAResult<CommerceWebhookEvent>.Failure("Commerce webhook event was not found.");
                if (CommerceWebhookStatuses.IsTerminal(existing.Status))
                    return AZOAResult<CommerceWebhookEvent>.Success(existing);

                var update = SurrealWriter.UpdateOnly<CommerceWebhookEvent>(recordId)
                    .Where(row => row.Status == existing.Status)
                    .Set(row => row.Status, status);

                var response = await SurrealTransientConflict.RetryOnConflictAsync(async () =>
                {
                    var result = await executor.ExecuteAsync(update.Build(), ct);
                    result.EnsureAllOk();
                    return result;
                }, ct);

                var saved = response.GetValues<CommerceWebhookEvent>(0).SingleOrDefault();
                if (saved is not null)
                    return AZOAResult<CommerceWebhookEvent>.Success(saved);
            }

            return AZOAResult<CommerceWebhookEvent>.Failure("Commerce webhook event status changed concurrently; retry the delivery.");
        }
        catch (Exception ex)
        {
            return new AZOAResult<CommerceWebhookEvent>().CaptureException(ex, "Commerce webhook status update failed.");
        }
    }

    /// <inheritdoc />
    public async Task<AZOAResult<bool>> OwnsCheckoutSessionAsync(
        string environment, string stripeAccountId, string checkoutSessionId, string? paymentIntentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(environment) || string.IsNullOrWhiteSpace(stripeAccountId))
            return AZOAResult<bool>.Failure("Environment and account id are required.");
        if (string.IsNullOrWhiteSpace(checkoutSessionId) && string.IsNullOrWhiteSpace(paymentIntentId))
            return AZOAResult<bool>.Success(false);

        try
        {
            var env = environment.Trim();
            var acct = stripeAccountId.Trim();

            if (!string.IsNullOrWhiteSpace(checkoutSessionId))
            {
                var cs = checkoutSessionId.Trim();
                var claimBySession = SurrealQuery.Of(ClaimBySessionStatement)
                    .WithParam("_env", env)
                    .WithParam("_acct", acct)
                    .WithParam("_cs", cs);
                if ((await executor.QueryAsync<string>(claimBySession, ct)).Any())
                    return AZOAResult<bool>.Success(true);

                var subscriptionBySession = SurrealQuery.Of(SubscriptionBySessionStatement)
                    .WithParam("_env", env)
                    .WithParam("_acct", acct)
                    .WithParam("_cs", cs);
                if ((await executor.QueryAsync<string>(subscriptionBySession, ct)).Any())
                    return AZOAResult<bool>.Success(true);
            }

            if (!string.IsNullOrWhiteSpace(paymentIntentId))
            {
                var pi = paymentIntentId.Trim();
                var paymentQuery = SurrealQuery.Of(PaymentByIntentStatement)
                    .WithParam("_env", env)
                    .WithParam("_acct", acct)
                    .WithParam("_pi", pi);
                if ((await executor.QueryAsync<string>(paymentQuery, ct)).Any())
                    return AZOAResult<bool>.Success(true);

                var claimQuery = SurrealQuery.Of(ClaimByIntentStatement)
                    .WithParam("_env", env)
                    .WithParam("_acct", acct)
                    .WithParam("_pi", pi);
                if ((await executor.QueryAsync<string>(claimQuery, ct)).Any())
                    return AZOAResult<bool>.Success(true);

                var holdQuery = SurrealQuery.Of(HoldByIntentStatement)
                    .WithParam("_env", env)
                    .WithParam("_acct", acct)
                    .WithParam("_pi", pi);
                if ((await executor.QueryAsync<string>(holdQuery, ct)).Any())
                    return AZOAResult<bool>.Success(true);
            }

            return AZOAResult<bool>.Success(false);
        }
        catch (Exception ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "Checkout session ownership read failed.");
        }
    }

    private async Task<CommerceWebhookEvent?> FindByInboxKeyAsync(
        string environment, string stripeAccountId, string stripeEventId, CancellationToken ct)
    {
        var query = SurrealQuery.Of(FindByInboxKeyStatement)
            .WithParam("_env", environment)
            .WithParam("_acct", stripeAccountId)
            .WithParam("_eid", stripeEventId);
        return (await executor.QueryAsync<CommerceWebhookEvent>(query, ct)).FirstOrDefault();
    }
}
