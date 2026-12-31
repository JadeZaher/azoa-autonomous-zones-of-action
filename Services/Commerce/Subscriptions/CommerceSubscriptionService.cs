// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Ledger;
using AZOA.WebAPI.Services.Commerce.Registration;

namespace AZOA.WebAPI.Services.Commerce.Subscriptions;

public sealed record CreateCommerceSubscriptionCheckoutRequest(
    string Environment,
    string CustomerEmail,
    string ExternalCustomerId,
    string ExternalReferenceId,
    string ProductName,
    long UnitAmountMinor,
    string Currency,
    string SuccessUrl,
    string CancelUrl,
    string? CustomerName = null,
    string? PayeeId = null,
    int? PlatformFeeBps = null,
    string? IdempotencyKey = null);

public sealed record CreateCommerceSubscriptionCheckoutResponse(
    string SubscriptionIntentId,
    string CheckoutSessionId,
    string? CheckoutUrl,
    string StripeCustomerId);

public sealed record CancelCommerceSubscriptionRequest(
    string Environment,
    bool AtPeriodEnd);

public sealed record CancelCommerceSubscriptionResponse(
    string SubscriptionId,
    bool CancelAtPeriodEnd,
    string Status);

public sealed record ChangeCommerceSubscriptionPriceRequest(
    string Environment,
    string NewProductName,
    long NewUnitAmountMinor,
    string Currency,
    string ProrationBehavior = "create_prorations");

public sealed record ChangeCommerceSubscriptionPriceResponse(
    string SubscriptionId,
    DateTimeOffset? ScheduledEffectiveAt);

public sealed record CreateCommercePortalSessionRequest(
    string Environment,
    string StripeCustomerId,
    string ReturnUrl);

public sealed record CreateCommercePortalSessionResponse(
    string PortalUrl);

/// <summary>Commerce subscription checkout, lifecycle mutations, and Billing Portal sessions.</summary>
public sealed class CommerceSubscriptionService(
    ICommerceMoneyStore store,
    ICommerceCredentialResolver resolver,
    ICommerceStripeClient stripeClient,
    ICommerceHolonProjector? holonProjector = null,
    ILogger<CommerceSubscriptionService>? logger = null,
    TimeProvider? clock = null)
{
    private const long MaxMoneyMinor = 100_000_000_000;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private static readonly HashSet<string> AllowedProrationBehaviors = new(StringComparer.Ordinal)
    {
        "create_prorations",
        "none",
        "always_invoice",
    };

    public async Task<AZOAResult<CreateCommerceSubscriptionCheckoutResponse>> CreateCheckoutAsync(
        string subProductId,
        CreateCommerceSubscriptionCheckoutRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(request.CustomerEmail))
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode("CustomerEmail is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.ExternalCustomerId))
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode("ExternalCustomerId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.ExternalReferenceId))
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode("ExternalReferenceId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.ProductName))
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode("ProductName is required.", AzoaErrorCodes.InvalidRequest);
        if (request.UnitAmountMinor <= 0 || request.UnitAmountMinor > MaxMoneyMinor)
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode($"UnitAmountMinor must be between 1 and {MaxMoneyMinor}.", AzoaErrorCodes.InvalidRequest);

        var currency = NormalizeCurrency(request.Currency);
        if (currency is null)
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode("Currency must be a 3-letter ISO currency code.", AzoaErrorCodes.InvalidRequest);

        if (request.PlatformFeeBps is < 0 or > 10_000)
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode("PlatformFeeBps must be between 0 and 10000.", AzoaErrorCodes.InvalidRequest);

        var subProduct = await store.GetSubProductAsync(subProductId, ct);
        var caps = CommerceSubProductService.ReadCapabilities(subProduct);

        if (!IsValidReturnUrl(request.SuccessUrl, caps.AllowedReturnOrigins, out var successUrlErr))
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode($"Invalid SuccessUrl: {successUrlErr}", AzoaErrorCodes.InvalidRequest);
        if (!IsValidReturnUrl(request.CancelUrl, caps.AllowedReturnOrigins, out var cancelUrlErr))
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode($"Invalid CancelUrl: {cancelUrlErr}", AzoaErrorCodes.InvalidRequest);

        var resolution = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!resolution.Resolved)
        {
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode(
                resolution.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var ctx = resolution.Context!;
        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, ctx.BindingId);

        string? connectedStripeAccountId = null;
        if (!string.IsNullOrWhiteSpace(request.PayeeId))
        {
            var payeeResolution = await ResolvePayeeConnectedAccountAsync<CreateCommerceSubscriptionCheckoutResponse>(
                request.PayeeId, subProductId, env, canonicalBinding, ct);
            if (payeeResolution.Error is not null)
                return payeeResolution.Error;
            connectedStripeAccountId = payeeResolution.StripeAccountId;
        }

        var token = string.IsNullOrWhiteSpace(request.IdempotencyKey)
            ? CommerceHashChain.NewKey()
            : request.IdempotencyKey.Trim();
        var subscriptionIntentId = $"subint_{CommerceHashChain.NewKey()}";

        var customerCall = await stripeClient.CreateCustomerAsync(ctx, new CommerceCustomerRequest(
            Email: request.CustomerEmail.Trim(),
            Name: string.IsNullOrWhiteSpace(request.CustomerName) ? null : request.CustomerName.Trim(),
            SubProductId: subProductId,
            ExternalCustomerId: request.ExternalCustomerId.Trim(),
            IdempotencyKey: $"azoa-cx-cust-{token}"), ct);
        if (!customerCall.Succeeded || customerCall.Outcome?.Value is null)
        {
            var reason = customerCall.Refusal?.Message ?? customerCall.Outcome?.Detail.Code ?? "customer_create_failed";
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode(
                $"Customer creation did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var stripeCustomer = customerCall.Outcome.Value;
        var sessionCall = await stripeClient.CreateSubscriptionCheckoutSessionAsync(ctx, new CommerceSubscriptionCheckoutSessionRequest(
            SubProductId: subProductId,
            SubscriptionIntentId: subscriptionIntentId,
            ExternalReferenceId: request.ExternalReferenceId.Trim(),
            StripeCustomerId: stripeCustomer.Id,
            ProductName: request.ProductName.Trim(),
            UnitAmountMinor: request.UnitAmountMinor,
            Currency: currency,
            SuccessUrl: request.SuccessUrl.Trim(),
            CancelUrl: request.CancelUrl.Trim(),
            ConnectedAccountId: connectedStripeAccountId,
            ApplicationFeeBps: request.PlatformFeeBps,
            IdempotencyKey: $"azoa-cx-subchk-{token}"), ct);
        if (!sessionCall.Succeeded || sessionCall.Outcome?.Value is null)
        {
            var reason = sessionCall.Refusal?.Message ?? sessionCall.Outcome?.Detail.Code ?? "subscription_checkout_failed";
            return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.FailureWithCode(
                $"Subscription checkout session creation did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var session = sessionCall.Outcome.Value;
        var now = _clock.GetUtcNow();
        var subRow = new CommerceSubscription
        {
            Id = subscriptionIntentId,
            BrokerId = ctx.StripeAccountId,
            SubProductId = subProductId,
            Environment = env,
            BindingId = canonicalBinding,
            StripeAccountId = ctx.StripeAccountId,
            ExternalReferenceId = request.ExternalReferenceId.Trim(),
            StripeSubscriptionId = session.SubscriptionId,
            StripeCheckoutSessionId = session.Id,
            StripeCustomerId = stripeCustomer.Id,
            Status = "pending",
            AmountMinor = request.UnitAmountMinor,
            Currency = currency,
            PayeeId = string.IsNullOrWhiteSpace(request.PayeeId)
                ? null
                : CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, request.PayeeId.Trim()),
            CancelAtPeriodEnd = false,
            Version = 0,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await TryPersistNewSubscriptionAsync(subRow, ct);
        await TryProjectSubscriptionAsync(subRow, ct);

        return AZOAResult<CreateCommerceSubscriptionCheckoutResponse>.Success(new CreateCommerceSubscriptionCheckoutResponse(
            SubscriptionIntentId: subscriptionIntentId,
            CheckoutSessionId: session.Id,
            CheckoutUrl: session.Url,
            StripeCustomerId: stripeCustomer.Id));
    }

    public async Task<AZOAResult<CancelCommerceSubscriptionResponse>> CancelAsync(
        string subProductId,
        string subscriptionId,
        CancelCommerceSubscriptionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<CancelCommerceSubscriptionResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(subscriptionId))
            return AZOAResult<CancelCommerceSubscriptionResponse>.FailureWithCode("SubscriptionId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<CancelCommerceSubscriptionResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        var resolution = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!resolution.Resolved)
        {
            return AZOAResult<CancelCommerceSubscriptionResponse>.FailureWithCode(
                resolution.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var ctx = resolution.Context!;
        var trimmedSubId = subscriptionId.Trim();
        var existingCall = await stripeClient.GetSubscriptionAsync(ctx, trimmedSubId, ct);
        if (existingCall.Outcome is { Kind: StripeOutcomeKind.Refused, Refusal: StripeRefusalReason.NotFound })
            return AZOAResult<CancelCommerceSubscriptionResponse>.FailureWithCode("Subscription not found.", AzoaErrorCodes.NotFound);
        if (!existingCall.Succeeded || existingCall.Outcome?.Value is null)
        {
            var reason = existingCall.Refusal?.Message ?? existingCall.Outcome?.Detail.Code ?? "subscription_fetch_failed";
            return AZOAResult<CancelCommerceSubscriptionResponse>.FailureWithCode(
                $"Subscription lookup did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        if (!OwnsSubscription(existingCall.Outcome.Value, subProductId))
            return AZOAResult<CancelCommerceSubscriptionResponse>.FailureWithCode("Subscription not found.", AzoaErrorCodes.NotFound);

        var cancelCall = await stripeClient.CancelSubscriptionAsync(ctx, new CommerceCancelSubscriptionRequest(trimmedSubId, request.AtPeriodEnd), ct);
        if (!cancelCall.Succeeded || cancelCall.Outcome?.Value is null)
        {
            var reason = cancelCall.Refusal?.Message ?? cancelCall.Outcome?.Detail.Code ?? "subscription_cancel_failed";
            return AZOAResult<CancelCommerceSubscriptionResponse>.FailureWithCode(
                $"Subscription cancellation did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var updated = cancelCall.Outcome.Value;
        var storedSub = await TryFindSubscriptionAsync(env, ctx.StripeAccountId, trimmedSubId, ct);
        if (storedSub is not null)
        {
            var nextRow = CloneForUpdate(storedSub, _clock.GetUtcNow());
            nextRow.Status = MapSubscriptionStatus(updated.Status);
            nextRow.CancelAtPeriodEnd = updated.CancelAtPeriodEnd;
            nextRow.CurrentPeriodEnd = updated.CurrentPeriodEnd;
            nextRow.LastError = null;
            await TryUpdateSubscriptionAsync(storedSub.Version, nextRow, ct);
            await TryProjectSubscriptionAsync(nextRow, ct);
        }

        return AZOAResult<CancelCommerceSubscriptionResponse>.Success(new CancelCommerceSubscriptionResponse(
            SubscriptionId: updated.Id,
            CancelAtPeriodEnd: updated.CancelAtPeriodEnd,
            Status: updated.Status));
    }

    public async Task<AZOAResult<ChangeCommerceSubscriptionPriceResponse>> ChangePriceAsync(
        string subProductId,
        string subscriptionId,
        ChangeCommerceSubscriptionPriceRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(subscriptionId))
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode("SubscriptionId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(request.NewProductName))
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode("NewProductName is required.", AzoaErrorCodes.InvalidRequest);
        if (request.NewUnitAmountMinor <= 0 || request.NewUnitAmountMinor > MaxMoneyMinor)
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode($"NewUnitAmountMinor must be between 1 and {MaxMoneyMinor}.", AzoaErrorCodes.InvalidRequest);

        var currency = NormalizeCurrency(request.Currency);
        if (currency is null)
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode("Currency must be a 3-letter ISO currency code.", AzoaErrorCodes.InvalidRequest);

        var proration = string.IsNullOrWhiteSpace(request.ProrationBehavior) ? "create_prorations" : request.ProrationBehavior.Trim();
        if (!AllowedProrationBehaviors.Contains(proration))
        {
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode(
                "ProrationBehavior must be 'create_prorations', 'none', or 'always_invoice'.",
                AzoaErrorCodes.InvalidRequest);
        }

        var resolution = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!resolution.Resolved)
        {
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode(
                resolution.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var ctx = resolution.Context!;
        var trimmedSubId = subscriptionId.Trim();
        var existingCall = await stripeClient.GetSubscriptionAsync(ctx, trimmedSubId, ct);
        if (existingCall.Outcome is { Kind: StripeOutcomeKind.Refused, Refusal: StripeRefusalReason.NotFound })
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode("Subscription not found.", AzoaErrorCodes.NotFound);
        if (!existingCall.Succeeded || existingCall.Outcome?.Value is null)
        {
            var reason = existingCall.Refusal?.Message ?? existingCall.Outcome?.Detail.Code ?? "subscription_fetch_failed";
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode(
                $"Subscription lookup did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var existing = existingCall.Outcome.Value;
        if (!OwnsSubscription(existing, subProductId))
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode("Subscription not found.", AzoaErrorCodes.NotFound);
        if (existing.Items.Count == 0)
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode("Subscription has no updatable items.", AzoaErrorCodes.OperationNotAllowed);

        var priceCall = await stripeClient.CreateRecurringPriceAsync(ctx, new CommerceCreateRecurringPriceRequest(
            ProductName: request.NewProductName.Trim(),
            UnitAmountMinor: request.NewUnitAmountMinor,
            Currency: currency,
            SubProductId: subProductId), ct);
        if (!priceCall.Succeeded || priceCall.Outcome?.Value is null)
        {
            var reason = priceCall.Refusal?.Message ?? priceCall.Outcome?.Detail.Code ?? "price_create_failed";
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode(
                $"Recurring price creation did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var updateCall = await stripeClient.UpdateSubscriptionPriceAsync(ctx, new CommerceUpdateSubscriptionPriceRequest(
            SubscriptionId: trimmedSubId,
            SubscriptionItemId: existing.Items[0].Id,
            NewPriceId: priceCall.Outcome.Value.Id,
            ProrationBehavior: proration), ct);
        if (!updateCall.Succeeded || updateCall.Outcome?.Value is null)
        {
            var reason = updateCall.Refusal?.Message ?? updateCall.Outcome?.Detail.Code ?? "subscription_update_failed";
            return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.FailureWithCode(
                $"Subscription price update did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var updated = updateCall.Outcome.Value;
        var storedSub = await TryFindSubscriptionAsync(env, ctx.StripeAccountId, trimmedSubId, ct);
        if (storedSub is not null)
        {
            var nextRow = CloneForUpdate(storedSub, _clock.GetUtcNow());
            nextRow.PriceId = priceCall.Outcome.Value.Id;
            nextRow.AmountMinor = request.NewUnitAmountMinor;
            nextRow.Currency = currency;
            nextRow.Status = MapSubscriptionStatus(updated.Status);
            nextRow.CurrentPeriodEnd = updated.CurrentPeriodEnd;
            nextRow.LastError = null;
            await TryUpdateSubscriptionAsync(storedSub.Version, nextRow, ct);
            await TryProjectSubscriptionAsync(nextRow, ct);
        }

        return AZOAResult<ChangeCommerceSubscriptionPriceResponse>.Success(new ChangeCommerceSubscriptionPriceResponse(
            SubscriptionId: updated.Id,
            ScheduledEffectiveAt: updated.CurrentPeriodEnd));
    }

    public async Task<AZOAResult<CreateCommercePortalSessionResponse>> CreatePortalSessionAsync(
        string subProductId,
        CreateCommercePortalSessionRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<CreateCommercePortalSessionResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<CreateCommercePortalSessionResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(request.StripeCustomerId))
            return AZOAResult<CreateCommercePortalSessionResponse>.FailureWithCode("StripeCustomerId is required.", AzoaErrorCodes.InvalidRequest);

        var subProduct = await store.GetSubProductAsync(subProductId, ct);
        var caps = CommerceSubProductService.ReadCapabilities(subProduct);
        if (!IsValidReturnUrl(request.ReturnUrl, caps.AllowedReturnOrigins, out var returnUrlErr))
            return AZOAResult<CreateCommercePortalSessionResponse>.FailureWithCode($"Invalid ReturnUrl: {returnUrlErr}", AzoaErrorCodes.InvalidRequest);

        var resolution = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!resolution.Resolved)
        {
            return AZOAResult<CreateCommercePortalSessionResponse>.FailureWithCode(
                resolution.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var call = await stripeClient.CreateBillingPortalSessionAsync(resolution.Context!, new CommerceBillingPortalSessionRequest(
            StripeCustomerId: request.StripeCustomerId.Trim(),
            ReturnUrl: request.ReturnUrl.Trim()), ct);
        if (!call.Succeeded || call.Outcome?.Value is null)
        {
            var reason = call.Refusal?.Message ?? call.Outcome?.Detail.Code ?? "portal_session_failed";
            return AZOAResult<CreateCommercePortalSessionResponse>.FailureWithCode(
                $"Billing portal session creation did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        return AZOAResult<CreateCommercePortalSessionResponse>.Success(new CreateCommercePortalSessionResponse(call.Outcome.Value.Url));
    }

    private async Task<(string? StripeAccountId, AZOAResult<T>? Error)> ResolvePayeeConnectedAccountAsync<T>(
        string payeeId, string subProductId, string env, string canonicalBinding, CancellationToken ct)
    {
        var payee = await store.GetPayeeAsync(payeeId, ct);
        if (payee is null)
            return (null, AZOAResult<T>.FailureWithCode($"Payee '{payeeId}' was not found.", AzoaErrorCodes.NotFound));

        var payeeBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, payee.BindingId);
        if (!string.Equals(payee.SubProductId, subProductId, StringComparison.Ordinal)
            || !string.Equals(payee.Environment, env, StringComparison.Ordinal)
            || !string.Equals(payeeBinding, canonicalBinding, StringComparison.Ordinal))
        {
            return (null, AZOAResult<T>.FailureWithCode($"Payee '{payeeId}' does not belong to this sub-product binding.", AzoaErrorCodes.Forbidden));
        }

        if (payee.Status is "invited" or "held" or "suspended" or "offboarded")
        {
            return (null, AZOAResult<T>.FailureWithCode($"Payee '{payeeId}' cannot accept payments (status: {payee.Status}).", AzoaErrorCodes.OperationNotAllowed));
        }

        if (string.IsNullOrWhiteSpace(payee.ConnectedAccountId))
            return (null, AZOAResult<T>.FailureWithCode($"Payee '{payeeId}' has no connected account.", AzoaErrorCodes.OperationNotAllowed));

        var connected = await store.GetConnectedAccountAsync(payee.ConnectedAccountId, ct);
        if (connected is null || string.IsNullOrWhiteSpace(connected.StripeAccountId))
            return (null, AZOAResult<T>.FailureWithCode($"Connected account for payee '{payeeId}' was not found.", AzoaErrorCodes.OperationNotAllowed));

        return (connected.StripeAccountId, null);
    }

    private async Task TryPersistNewSubscriptionAsync(CommerceSubscription row, CancellationToken ct)
    {
        try
        {
            await store.TryCreateSubscriptionAsync(row, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to persist commerce_subscription row {SubscriptionId}: {ErrorType}", row.Id, ex.GetType().Name);
        }
    }

    private async Task<CommerceSubscription?> TryFindSubscriptionAsync(
        string env, string stripeAccountId, string stripeSubscriptionId, CancellationToken ct)
    {
        try
        {
            return await store.FindSubscriptionByStripeIdAsync(env, stripeAccountId, stripeSubscriptionId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to look up commerce_subscription for Stripe id {StripeSubscriptionId}: {ErrorType}", stripeSubscriptionId, ex.GetType().Name);
            return null;
        }
    }

    private async Task TryUpdateSubscriptionAsync(long expectedVersion, CommerceSubscription nextRow, CancellationToken ct)
    {
        try
        {
            await store.TryUpdateSubscriptionAsync(nextRow, expectedVersion, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to update commerce_subscription row {SubscriptionId}: {ErrorType}", nextRow.Id, ex.GetType().Name);
        }
    }

    private async Task TryProjectSubscriptionAsync(CommerceSubscription row, CancellationToken ct)
    {
        if (holonProjector is null)
            return;

        try
        {
            await holonProjector.ProjectSubscriptionAsync(new CommerceSubscriptionProjection(
                BrokerId: row.BrokerId,
                SubProductId: row.SubProductId,
                Environment: row.Environment,
                SubscriptionId: row.Id,
                ExternalReferenceId: row.ExternalReferenceId,
                AmountMinor: row.AmountMinor,
                Currency: row.Currency,
                Status: row.Status,
                StripeSubscriptionId: row.StripeSubscriptionId,
                StripeCheckoutSessionId: row.StripeCheckoutSessionId,
                PayeeId: row.PayeeId,
                CancelAtPeriodEnd: row.CancelAtPeriodEnd), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to project CommerceSubscription holon for {SubscriptionId}: {ErrorType}", row.Id, ex.GetType().Name);
        }
    }

    private static CommerceSubscription CloneForUpdate(CommerceSubscription source, DateTimeOffset now) => new()
    {
        Id = source.Id,
        BrokerId = source.BrokerId,
        SubProductId = source.SubProductId,
        Environment = source.Environment,
        BindingId = source.BindingId,
        StripeAccountId = source.StripeAccountId,
        ExternalReferenceId = source.ExternalReferenceId,
        StripeSubscriptionId = source.StripeSubscriptionId,
        StripeCheckoutSessionId = source.StripeCheckoutSessionId,
        StripeCustomerId = source.StripeCustomerId,
        PriceId = source.PriceId,
        Status = source.Status,
        AmountMinor = source.AmountMinor,
        Currency = source.Currency,
        PayeeId = source.PayeeId,
        CancelAtPeriodEnd = source.CancelAtPeriodEnd,
        CurrentPeriodEnd = source.CurrentPeriodEnd,
        HolonId = source.HolonId,
        LastError = source.LastError,
        Version = source.Version + 1,
        CreatedAt = source.CreatedAt,
        UpdatedAt = now,
    };

    private static string MapSubscriptionStatus(string stripeStatus) => stripeStatus switch
    {
        "pending"
        or "incomplete"
        or "incomplete_expired"
        or "trialing"
        or "active"
        or "past_due"
        or "canceled"
        or "unpaid"
        or "paused" => stripeStatus,
        _ => "pending",
    };

    private static bool OwnsSubscription(CommerceSubscriptionResult subscription, string subProductId)
        => subscription.Metadata.TryGetValue("azoa_tenant", out var tenant)
           && string.Equals(tenant, subProductId, StringComparison.Ordinal)
           && subscription.Metadata.TryGetValue("azoa_rail", out var rail)
           && string.Equals(rail, "goods", StringComparison.Ordinal);

    private static string? NormalizeCurrency(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed.Length != 3 || !trimmed.All(char.IsAsciiLetterLower))
            return null;
        return trimmed;
    }

    private static bool IsValidReturnUrl(string? rawUrl, IReadOnlyList<string>? allowedOrigins, out string error)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "URL is required.";
            return false;
        }
        if (!CommerceSubProductService.TryNormalizeOrigin(rawUrl.Trim(), out var origin))
        {
            error = "URL must be a well-formed HTTPS (or loopback HTTP) absolute URL without credentials or fragments.";
            return false;
        }
        if (allowedOrigins is { Count: > 0 }
            && !allowedOrigins.Any(a => string.Equals(a, origin, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"Origin '{origin}' is not in the sub-product's allowedReturnOrigins.";
            return false;
        }
        error = string.Empty;
        return true;
    }
}
