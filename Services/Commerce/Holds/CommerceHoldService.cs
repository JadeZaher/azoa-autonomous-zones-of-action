// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;

namespace AZOA.WebAPI.Services.Commerce.Holds;

public sealed record CreateCommerceHoldRequest(
    string Environment,
    string ExternalReferenceId,
    long AmountMinor,
    string Currency,
    string CustomerEmail,
    string IdempotencyKey,
    string? StripeCustomerId = null,
    string? PayeeId = null,
    int? PlatformFeeBps = null,
    string? Description = null);

public sealed record CreateCommerceHoldResponse(
    string HoldId,
    string PaymentIntentId,
    string? ClientSecret,
    string Status,
    DateTimeOffset ExpiresAtUtc);

public sealed record CaptureCommerceHoldRequest(
    string Environment,
    string IdempotencyKey,
    long? AmountMinor = null);

public sealed record CaptureCommerceHoldResponse(
    string HoldId,
    string PaymentIntentId,
    string Status,
    long CapturedAmountMinor);

public sealed record ReleaseCommerceHoldRequest(
    string Environment,
    string IdempotencyKey,
    string? Reason = null);

public sealed record ReleaseCommerceHoldResponse(
    string HoldId,
    string PaymentIntentId,
    string Status);

public sealed record GetCommerceHoldResponse(
    string HoldId,
    string PaymentIntentId,
    string Status,
    long AmountMinor,
    long AmountReceivedMinor,
    string Currency,
    string? ExternalReferenceId);

public sealed record RefundCommerceHoldRequest(
    string Environment,
    string IdempotencyKey,
    long? AmountMinor = null,
    string? Reason = null);

public sealed record RefundCommerceHoldResponse(
    string RefundId,
    string HoldId,
    string PaymentIntentId,
    string Status,
    long AmountMinor);

public sealed record PayoutCommerceHoldRequest(
    string Environment,
    string PayeeId,
    long AmountMinor,
    string IdempotencyKey);

public sealed record PayoutCommerceHoldResponse(
    string TransferId,
    string HoldId,
    string PayeeId,
    long AmountMinor,
    string Currency,
    string Status);

/// <summary>Manual-capture card holds (<c>capture_method=manual</c>) for commerce sub-products.</summary>
public sealed class CommerceHoldService(
    ICommerceMoneyStore store,
    ICommerceCredentialResolver resolver,
    ICommerceStripeClient stripeClient,
    TimeProvider? clock = null)
{
    private const long MaxMoneyMinor = 100_000_000_000;
    private static readonly TimeSpan StandardCardAuthHoldWindow = TimeSpan.FromDays(7);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AZOAResult<CreateCommerceHoldResponse>> CreateHoldAsync(
        string subProductId,
        CreateCommerceHoldRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(request.ExternalReferenceId))
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode("ExternalReferenceId is required.", AzoaErrorCodes.InvalidRequest);
        if (request.AmountMinor <= 0 || request.AmountMinor > MaxMoneyMinor)
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode($"AmountMinor must be between 1 and {MaxMoneyMinor}.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.CustomerEmail))
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode("CustomerEmail is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode("IdempotencyKey is required.", AzoaErrorCodes.InvalidRequest);

        var currency = NormalizeCurrency(request.Currency);
        if (currency is null)
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode("Currency must be a 3-letter ISO currency code.", AzoaErrorCodes.InvalidRequest);

        if (request.PlatformFeeBps is < 0 or > 10_000)
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode("PlatformFeeBps must be between 0 and 10000.", AzoaErrorCodes.InvalidRequest);

        var resolution = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!resolution.Resolved)
        {
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode(
                resolution.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var ctx = resolution.Context!;
        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, ctx.BindingId);

        string? connectedStripeAccountId = null;
        long? applicationFeeMinor = null;
        if (!string.IsNullOrWhiteSpace(request.PayeeId))
        {
            var payeeResolution = await ResolvePayeeConnectedAccountAsync<CreateCommerceHoldResponse>(
                request.PayeeId, subProductId, env, canonicalBinding, ct);
            if (payeeResolution.Error is not null)
                return payeeResolution.Error;
            connectedStripeAccountId = payeeResolution.StripeAccountId;
            if (request.PlatformFeeBps is > 0)
            {
                applicationFeeMinor = (long)Math.Round(
                    request.AmountMinor * request.PlatformFeeBps.Value / 10_000m,
                    MidpointRounding.AwayFromZero);
            }
        }

        var call = await stripeClient.CreateHoldPaymentIntentAsync(ctx, new CommerceCreateHoldPaymentIntentRequest(
            SubProductId: subProductId,
            ExternalReferenceId: request.ExternalReferenceId.Trim(),
            AmountMinor: request.AmountMinor,
            Currency: currency,
            CustomerEmail: request.CustomerEmail.Trim(),
            StripeCustomerId: string.IsNullOrWhiteSpace(request.StripeCustomerId) ? null : request.StripeCustomerId.Trim(),
            ConnectedAccountId: connectedStripeAccountId,
            ApplicationFeeAmountMinor: applicationFeeMinor,
            Description: string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            IdempotencyKey: $"azoa-cx-hold-{request.IdempotencyKey.Trim()}"), ct);
        if (!call.Succeeded || call.Outcome?.Value is null)
        {
            var reason = call.Refusal?.Message ?? call.Outcome?.Detail.Code ?? "hold_create_failed";
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode(
                $"Hold creation did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var pi = call.Outcome.Value;
        var createdAt = pi.CreatedAtUtc ?? _clock.GetUtcNow();
        return AZOAResult<CreateCommerceHoldResponse>.Success(new CreateCommerceHoldResponse(
            HoldId: pi.Id,
            PaymentIntentId: pi.Id,
            ClientSecret: pi.ClientSecret,
            Status: pi.Status,
            ExpiresAtUtc: createdAt.Add(StandardCardAuthHoldWindow)));
    }

    public async Task<AZOAResult<CaptureCommerceHoldResponse>> CaptureHoldAsync(
        string subProductId,
        string holdId,
        CaptureCommerceHoldRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(holdId))
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode("HoldId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode("IdempotencyKey is required.", AzoaErrorCodes.InvalidRequest);
        if (request.AmountMinor is <= 0 or > MaxMoneyMinor)
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode($"AmountMinor must be between 1 and {MaxMoneyMinor}.", AzoaErrorCodes.InvalidRequest);

        var rowCtxResult = await ResolveRowContextAsync<CaptureCommerceHoldResponse>(subProductId, env, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;
        var rowCtx = rowCtxResult.Context!;

        var trimmedHoldId = holdId.Trim();
        var existingCall = await stripeClient.GetPaymentIntentAsync(rowCtx, trimmedHoldId, ct);
        if (existingCall.Outcome is { Kind: StripeOutcomeKind.Refused, Refusal: StripeRefusalReason.NotFound })
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);
        if (!existingCall.Succeeded || existingCall.Outcome?.Value is null)
        {
            var reason = existingCall.Refusal?.Message ?? existingCall.Outcome?.Detail.Code ?? "hold_lookup_failed";
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode(
                $"Hold lookup did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var existing = existingCall.Outcome.Value;
        if (!OwnsPaymentIntent(existing, subProductId))
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);

        if (request.AmountMinor is { } requestedAmount && requestedAmount > existing.AmountMinor)
        {
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode(
                "Capture amount cannot exceed the authorized hold amount.",
                AzoaErrorCodes.InvalidRequest);
        }

        var captureCall = await stripeClient.CapturePaymentIntentAsync(rowCtx, new CommerceCapturePaymentIntentRequest(
            PaymentIntentId: trimmedHoldId,
            AmountToCaptureMinor: request.AmountMinor,
            IdempotencyKey: $"azoa-cx-hold-cap-{request.IdempotencyKey.Trim()}"), ct);
        if (!captureCall.Succeeded || captureCall.Outcome?.Value is null)
        {
            var reason = captureCall.Refusal?.Message ?? captureCall.Outcome?.Detail.Code ?? "hold_capture_failed";
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode(
                $"Hold capture did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var captured = captureCall.Outcome.Value;
        return AZOAResult<CaptureCommerceHoldResponse>.Success(new CaptureCommerceHoldResponse(
            HoldId: captured.Id,
            PaymentIntentId: captured.Id,
            Status: captured.Status,
            CapturedAmountMinor: captured.AmountReceivedMinor));
    }

    public async Task<AZOAResult<ReleaseCommerceHoldResponse>> ReleaseHoldAsync(
        string subProductId,
        string holdId,
        ReleaseCommerceHoldRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(holdId))
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode("HoldId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode("IdempotencyKey is required.", AzoaErrorCodes.InvalidRequest);

        var rowCtxResult = await ResolveRowContextAsync<ReleaseCommerceHoldResponse>(subProductId, env, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;
        var rowCtx = rowCtxResult.Context!;

        var trimmedHoldId = holdId.Trim();
        var existingCall = await stripeClient.GetPaymentIntentAsync(rowCtx, trimmedHoldId, ct);
        if (existingCall.Outcome is { Kind: StripeOutcomeKind.Refused, Refusal: StripeRefusalReason.NotFound })
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);
        if (!existingCall.Succeeded || existingCall.Outcome?.Value is null)
        {
            var reason = existingCall.Refusal?.Message ?? existingCall.Outcome?.Detail.Code ?? "hold_lookup_failed";
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode(
                $"Hold lookup did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        if (!OwnsPaymentIntent(existingCall.Outcome.Value, subProductId))
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);

        var cancelCall = await stripeClient.CancelPaymentIntentAsync(rowCtx, new CommerceCancelPaymentIntentRequest(
            PaymentIntentId: trimmedHoldId,
            CancellationReason: string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            IdempotencyKey: $"azoa-cx-hold-rel-{request.IdempotencyKey.Trim()}"), ct);
        if (!cancelCall.Succeeded || cancelCall.Outcome?.Value is null)
        {
            var reason = cancelCall.Refusal?.Message ?? cancelCall.Outcome?.Detail.Code ?? "hold_release_failed";
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode(
                $"Hold release did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var canceled = cancelCall.Outcome.Value;
        return AZOAResult<ReleaseCommerceHoldResponse>.Success(new ReleaseCommerceHoldResponse(
            HoldId: canceled.Id,
            PaymentIntentId: canceled.Id,
            Status: canceled.Status));
    }

    public async Task<AZOAResult<GetCommerceHoldResponse>> GetHoldAsync(
        string subProductId,
        string holdId,
        string environment,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<GetCommerceHoldResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(holdId))
            return AZOAResult<GetCommerceHoldResponse>.FailureWithCode("HoldId is required.", AzoaErrorCodes.InvalidRequest);

        var env = environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<GetCommerceHoldResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        var rowCtxResult = await ResolveRowContextAsync<GetCommerceHoldResponse>(subProductId, env, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;

        var trimmedHoldId = holdId.Trim();
        var lookupCall = await stripeClient.GetPaymentIntentAsync(rowCtxResult.Context!, trimmedHoldId, ct);
        if (lookupCall.Outcome is { Kind: StripeOutcomeKind.Refused, Refusal: StripeRefusalReason.NotFound })
            return AZOAResult<GetCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);
        if (!lookupCall.Succeeded || lookupCall.Outcome?.Value is null)
        {
            var reason = lookupCall.Refusal?.Message ?? lookupCall.Outcome?.Detail.Code ?? "hold_lookup_failed";
            return AZOAResult<GetCommerceHoldResponse>.FailureWithCode(
                $"Hold lookup did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var pi = lookupCall.Outcome.Value;
        if (!OwnsPaymentIntent(pi, subProductId))
            return AZOAResult<GetCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);

        pi.Metadata.TryGetValue("azoa_external_ref", out var externalRef);
        return AZOAResult<GetCommerceHoldResponse>.Success(new GetCommerceHoldResponse(
            HoldId: pi.Id,
            PaymentIntentId: pi.Id,
            Status: pi.Status,
            AmountMinor: pi.AmountMinor,
            AmountReceivedMinor: pi.AmountReceivedMinor,
            Currency: pi.Currency,
            ExternalReferenceId: string.IsNullOrWhiteSpace(externalRef) ? null : externalRef));
    }

    public async Task<AZOAResult<RefundCommerceHoldResponse>> RefundHoldAsync(
        string subProductId,
        string holdId,
        RefundCommerceHoldRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(holdId))
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode("HoldId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode("IdempotencyKey is required.", AzoaErrorCodes.InvalidRequest);
        if (request.AmountMinor is <= 0 or > MaxMoneyMinor)
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode($"AmountMinor must be between 1 and {MaxMoneyMinor}.", AzoaErrorCodes.InvalidRequest);

        var rowCtxResult = await ResolveRowContextAsync<RefundCommerceHoldResponse>(subProductId, env, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;
        var rowCtx = rowCtxResult.Context!;

        var trimmedHoldId = holdId.Trim();
        var lookupCall = await stripeClient.GetPaymentIntentAsync(rowCtx, trimmedHoldId, ct);
        if (lookupCall.Outcome is { Kind: StripeOutcomeKind.Refused, Refusal: StripeRefusalReason.NotFound })
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);
        if (!lookupCall.Succeeded || lookupCall.Outcome?.Value is null)
        {
            var reason = lookupCall.Refusal?.Message ?? lookupCall.Outcome?.Detail.Code ?? "hold_lookup_failed";
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                $"Hold lookup did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var pi = lookupCall.Outcome.Value;
        if (!OwnsPaymentIntent(pi, subProductId))
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);

        var refundAmount = request.AmountMinor ?? (pi.AmountReceivedMinor > 0 ? pi.AmountReceivedMinor : pi.AmountMinor);
        if (pi.AmountReceivedMinor > 0 && refundAmount > pi.AmountReceivedMinor)
        {
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                "Refund amount cannot exceed the captured hold amount.",
                AzoaErrorCodes.InvalidRequest);
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["azoa_rail"] = "goods",
            ["azoa_tenant"] = subProductId,
        };
        if (!string.IsNullOrWhiteSpace(request.Reason))
            metadata["reason"] = request.Reason.Trim();

        var refundCall = await stripeClient.CreateRefundAsync(rowCtx, new CommerceRefundRequest(
            PaymentIntentId: trimmedHoldId,
            AmountMinor: refundAmount,
            OrderId: trimmedHoldId,
            RefundId: request.IdempotencyKey.Trim(),
            IdempotencyKey: $"azoa-cx-hold-ref-{request.IdempotencyKey.Trim()}",
            Metadata: metadata), ct);
        if (!refundCall.Succeeded || refundCall.Outcome?.Value is null)
        {
            var reason = refundCall.Refusal?.Message ?? refundCall.Outcome?.Detail.Code ?? "hold_refund_failed";
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                $"Hold refund did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var refund = refundCall.Outcome.Value;
        return AZOAResult<RefundCommerceHoldResponse>.Success(new RefundCommerceHoldResponse(
            RefundId: refund.Id,
            HoldId: trimmedHoldId,
            PaymentIntentId: refund.PaymentIntentId,
            Status: refund.Status,
            AmountMinor: refund.AmountMinor));
    }

    public async Task<AZOAResult<PayoutCommerceHoldResponse>> PayoutHoldAsync(
        string subProductId,
        string holdId,
        PayoutCommerceHoldRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(subProductId))
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode("SubProductId is required.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(holdId))
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode("HoldId is required.", AzoaErrorCodes.InvalidRequest);

        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(request.PayeeId))
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode("PayeeId is required.", AzoaErrorCodes.InvalidRequest);
        if (request.AmountMinor <= 0 || request.AmountMinor > MaxMoneyMinor)
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode($"AmountMinor must be between 1 and {MaxMoneyMinor}.", AzoaErrorCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(request.IdempotencyKey))
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode("IdempotencyKey is required.", AzoaErrorCodes.InvalidRequest);

        var rowCtxResult = await ResolveRowContextAsync<PayoutCommerceHoldResponse>(subProductId, env, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;
        var rowCtx = rowCtxResult.Context!;

        var trimmedHoldId = holdId.Trim();
        var lookupCall = await stripeClient.GetPaymentIntentAsync(rowCtx, trimmedHoldId, ct);
        if (lookupCall.Outcome is { Kind: StripeOutcomeKind.Refused, Refusal: StripeRefusalReason.NotFound })
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);
        if (!lookupCall.Succeeded || lookupCall.Outcome?.Value is null)
        {
            var reason = lookupCall.Refusal?.Message ?? lookupCall.Outcome?.Detail.Code ?? "hold_lookup_failed";
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                $"Hold lookup did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var pi = lookupCall.Outcome.Value;
        if (!OwnsPaymentIntent(pi, subProductId))
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);

        if (!string.Equals(pi.Status, "succeeded", StringComparison.Ordinal))
        {
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                "Only captured holds can be paid out.",
                AzoaErrorCodes.OperationNotAllowed);
        }

        var maxTransfer = pi.AmountReceivedMinor > 0 ? pi.AmountReceivedMinor : pi.AmountMinor;
        if (request.AmountMinor > maxTransfer)
        {
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                "Payout amount cannot exceed the captured hold amount.",
                AzoaErrorCodes.InvalidRequest);
        }

        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, rowCtx.BindingId);
        var trimmedPayeeId = request.PayeeId.Trim();
        var payeeResolution = await ResolvePayeeConnectedAccountAsync<PayoutCommerceHoldResponse>(
            trimmedPayeeId, subProductId, env, canonicalBinding, ct);
        if (payeeResolution.Error is not null)
            return payeeResolution.Error;

        var trimmedKey = request.IdempotencyKey.Trim();
        var transferCall = await stripeClient.CreateTransferAsync(rowCtx, new CommerceTransferRequest(
            IntentId: $"hold-payout-{trimmedKey}",
            ConnectedAccountId: payeeResolution.StripeAccountId!,
            AmountMinorUnits: request.AmountMinor,
            Currency: pi.Currency,
            TransferGroup: $"azoa-hold-{trimmedHoldId}",
            IdempotencyKey: $"azoa-cx-hold-payout-v2-{trimmedKey}",
            SourceTransaction: pi.LatestChargeId), ct);
        if (!transferCall.Succeeded || transferCall.Outcome?.Value is null)
        {
            var reason = transferCall.Refusal?.Message ?? transferCall.Outcome?.Detail.Code ?? "hold_payout_failed";
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                $"Hold payout did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var transfer = transferCall.Outcome.Value;
        return AZOAResult<PayoutCommerceHoldResponse>.Success(new PayoutCommerceHoldResponse(
            TransferId: transfer.TransferId,
            HoldId: trimmedHoldId,
            PayeeId: trimmedPayeeId,
            AmountMinor: request.AmountMinor,
            Currency: pi.Currency,
            Status: "paid"));
    }

    private async Task<(CommerceStripeContext? Context, AZOAResult<T>? Error)> ResolveRowContextAsync<T>(
        string subProductId, string env, CancellationToken ct)
    {
        var newWork = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!newWork.Resolved)
        {
            return (null, AZOAResult<T>.FailureWithCode(
                newWork.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable));
        }

        var row = await resolver.ResolveForRowAsync(
            new CommerceBindingRow(newWork.Context!.BindingId, subProductId, env), ct);
        if (!row.Resolved)
        {
            return (null, AZOAResult<T>.FailureWithCode(
                row.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable));
        }

        return (row.Context!, null);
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

        if (payee.Status is "invited" or "suspended" or "offboarded")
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

    private static bool OwnsPaymentIntent(CommercePaymentIntentResult pi, string subProductId)
        => pi.Metadata.TryGetValue("azoa_tenant", out var tenant)
           && string.Equals(tenant, subProductId, StringComparison.Ordinal)
           && pi.Metadata.TryGetValue("azoa_rail", out var rail)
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
}
