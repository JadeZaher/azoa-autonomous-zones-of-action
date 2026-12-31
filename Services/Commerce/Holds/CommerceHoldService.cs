// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Payouts;
using AZOA.WebAPI.Services.Notifications;
using Microsoft.Extensions.Options;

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
    TimeProvider? clock = null,
    IOptions<CommerceMoneyOptions>? moneyOptions = null,
    ICommerceHolonProjector? holonProjector = null,
    ILogger<CommerceHoldService>? logger = null,
    IOperatorAlertSink? operatorAlerts = null)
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
        var trimmedExternalRef = request.ExternalReferenceId.Trim();
        var trimmedPayeeId = string.IsNullOrWhiteSpace(request.PayeeId) ? null : request.PayeeId.Trim();
        var trimmedCustomerId = string.IsNullOrWhiteSpace(request.StripeCustomerId) ? null : request.StripeCustomerId.Trim();

        string? connectedStripeAccountId = null;
        long? applicationFeeMinor = null;
        if (trimmedPayeeId is not null)
        {
            var payeeResolution = await ResolvePayeeConnectedAccountAsync<CreateCommerceHoldResponse>(
                trimmedPayeeId, subProductId, env, canonicalBinding, ct);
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

        var idempotencyKey = ScopedIdempotencyKey("azoa-cx-hold", subProductId, trimmedExternalRef, request.IdempotencyKey.Trim());
        var call = await stripeClient.CreateHoldPaymentIntentAsync(ctx, new CommerceCreateHoldPaymentIntentRequest(
            SubProductId: subProductId,
            ExternalReferenceId: trimmedExternalRef,
            AmountMinor: request.AmountMinor,
            Currency: currency,
            CustomerEmail: request.CustomerEmail.Trim(),
            StripeCustomerId: trimmedCustomerId,
            ConnectedAccountId: connectedStripeAccountId,
            ApplicationFeeAmountMinor: applicationFeeMinor,
            Description: string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            IdempotencyKey: idempotencyKey), ct);
        if (!call.Succeeded || call.Outcome?.Value is null)
        {
            var reason = call.Refusal?.Message ?? call.Outcome?.Detail.Code ?? "hold_create_failed";
            return AZOAResult<CreateCommerceHoldResponse>.FailureWithCode(
                $"Hold creation did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var pi = call.Outcome.Value;
        var createdAt = pi.CreatedAtUtc ?? _clock.GetUtcNow();
        var expiresAt = createdAt.Add(StandardCardAuthHoldWindow);
        var now = _clock.GetUtcNow();

        var holdRow = new CommerceHold
        {
            Id = pi.Id,
            BrokerId = ctx.StripeAccountId,
            SubProductId = subProductId,
            Environment = env,
            BindingId = canonicalBinding,
            StripeAccountId = ctx.StripeAccountId,
            ExternalReferenceId = trimmedExternalRef,
            PaymentIntentId = pi.Id,
            CustomerId = trimmedCustomerId,
            AmountMinor = request.AmountMinor,
            CapturedMinor = Math.Max(0, pi.AmountReceivedMinor),
            RefundedMinor = 0,
            TransferredMinor = 0,
            Currency = currency,
            Status = MapHoldStatus(pi.Status),
            PayeeId = trimmedPayeeId is null ? null : CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, trimmedPayeeId),
            TransferGroup = TransferGroupForHold(pi.Id),
            Version = 0,
            CreatedAt = createdAt,
            UpdatedAt = now,
            ExpiresAt = expiresAt,
        };

        await TryPersistNewHoldAsync(holdRow, ct);
        await TryProjectHoldAsync(holdRow, ct);

        return AZOAResult<CreateCommerceHoldResponse>.Success(new CreateCommerceHoldResponse(
            HoldId: pi.Id,
            PaymentIntentId: pi.Id,
            ClientSecret: pi.ClientSecret,
            Status: pi.Status,
            ExpiresAtUtc: expiresAt));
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

        var trimmedHoldId = holdId.Trim();
        var rowCtxResult = await ResolveRowContextAsync<CaptureCommerceHoldResponse>(subProductId, trimmedHoldId, env, allowTail: false, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;
        var rowCtx = rowCtxResult.Context!;
        var storedHold = rowCtxResult.StoredHold;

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

        var idempotencyKey = ScopedIdempotencyKey("azoa-cx-hold-cap", subProductId, trimmedHoldId, request.IdempotencyKey.Trim());
        var captureCall = await stripeClient.CapturePaymentIntentAsync(rowCtx, new CommerceCapturePaymentIntentRequest(
            PaymentIntentId: trimmedHoldId,
            AmountToCaptureMinor: request.AmountMinor,
            IdempotencyKey: idempotencyKey), ct);
        if (!captureCall.Succeeded || captureCall.Outcome?.Value is null)
        {
            var reason = captureCall.Refusal?.Message ?? captureCall.Outcome?.Detail.Code ?? "hold_capture_failed";
            await TryUpdateHoldStateAsync(storedHold, rowCtx, existing, h =>
            {
                h.LastError = SanitizeError(reason);
                h.UpdatedAt = _clock.GetUtcNow();
            }, ct);
            return AZOAResult<CaptureCommerceHoldResponse>.FailureWithCode(
                $"Hold capture did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var captured = captureCall.Outcome.Value;
        var updatedHold = await TryUpdateHoldStateAsync(storedHold, rowCtx, existing, h =>
        {
            h.CapturedMinor = Math.Max(0, captured.AmountReceivedMinor);
            h.Status = MapHoldStatus(captured.Status);
            h.LastError = null;
            h.UpdatedAt = _clock.GetUtcNow();
        }, ct);
        if (updatedHold is not null)
            await TryProjectHoldAsync(updatedHold, ct);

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

        var trimmedHoldId = holdId.Trim();
        var rowCtxResult = await ResolveRowContextAsync<ReleaseCommerceHoldResponse>(subProductId, trimmedHoldId, env, allowTail: false, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;
        var rowCtx = rowCtxResult.Context!;
        var storedHold = rowCtxResult.StoredHold;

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

        var existing = existingCall.Outcome.Value;
        if (!OwnsPaymentIntent(existing, subProductId))
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound);

        var idempotencyKey = ScopedIdempotencyKey("azoa-cx-hold-rel", subProductId, trimmedHoldId, request.IdempotencyKey.Trim());
        var cancelCall = await stripeClient.CancelPaymentIntentAsync(rowCtx, new CommerceCancelPaymentIntentRequest(
            PaymentIntentId: trimmedHoldId,
            CancellationReason: string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            IdempotencyKey: idempotencyKey), ct);
        if (!cancelCall.Succeeded || cancelCall.Outcome?.Value is null)
        {
            var reason = cancelCall.Refusal?.Message ?? cancelCall.Outcome?.Detail.Code ?? "hold_release_failed";
            await TryUpdateHoldStateAsync(storedHold, rowCtx, existing, h =>
            {
                h.LastError = SanitizeError(reason);
                h.UpdatedAt = _clock.GetUtcNow();
            }, ct);
            return AZOAResult<ReleaseCommerceHoldResponse>.FailureWithCode(
                $"Hold release did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var canceled = cancelCall.Outcome.Value;
        var updatedHold = await TryUpdateHoldStateAsync(storedHold, rowCtx, existing, h =>
        {
            h.Status = MapHoldStatus(canceled.Status);
            h.LastError = null;
            h.UpdatedAt = _clock.GetUtcNow();
        }, ct);
        if (updatedHold is not null)
            await TryProjectHoldAsync(updatedHold, ct);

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

        var trimmedHoldId = holdId.Trim();
        var rowCtxResult = await ResolveRowContextAsync<GetCommerceHoldResponse>(subProductId, trimmedHoldId, env, allowTail: true, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;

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
            ExternalReferenceId: string.IsNullOrWhiteSpace(externalRef) ? rowCtxResult.StoredHold?.ExternalReferenceId : externalRef));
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

        var trimmedHoldId = holdId.Trim();
        var trimmedKey = request.IdempotencyKey.Trim();
        var rowCtxResult = await ResolveRowContextAsync<RefundCommerceHoldResponse>(subProductId, trimmedHoldId, env, allowTail: true, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;
        var rowCtx = rowCtxResult.Context!;
        var storedHold = rowCtxResult.StoredHold;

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

        var baseCapturedMinor = pi.AmountReceivedMinor > 0 ? pi.AmountReceivedMinor : pi.AmountMinor;
        var refundAmount = request.AmountMinor ?? baseCapturedMinor;

        var refundsCall = await stripeClient.ListRefundsByPaymentIntentAsync(rowCtx, trimmedHoldId, ct);
        if (!refundsCall.Succeeded || refundsCall.Outcome?.Value is null || refundsCall.Outcome.Value.HasMore)
        {
            var reason = refundsCall.Refusal?.Message ?? refundsCall.Outcome?.Detail.Code ?? "refund_list_unavailable";
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                $"Could not verify existing refunds for hold: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var alreadyRefundedMinor = SumActiveRefunds(refundsCall.Outcome.Value.Refunds);
        if (pi.AmountReceivedMinor > 0 && alreadyRefundedMinor + refundAmount > baseCapturedMinor)
        {
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                "Refund amount cannot exceed the remaining refundable hold amount.",
                AzoaErrorCodes.InvalidRequest);
        }

        // C-1: Reverse any transfers that would leave the platform out of pocket BEFORE issuing the refund.
        var transferGroup = ResolveTransferGroup(storedHold, pi, trimmedHoldId);
        var transfersCall = await stripeClient.ListTransfersByGroupAsync(rowCtx, transferGroup, ct);
        if (!transfersCall.Succeeded || transfersCall.Outcome?.Value is null || transfersCall.Outcome.Value.HasMore)
        {
            var reason = transfersCall.Refusal?.Message ?? transfersCall.Outcome?.Detail.Code ?? "transfer_list_unavailable";
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                $"Could not verify existing transfers for hold: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var transfers = transfersCall.Outcome.Value.Transfers;
        var netTransferredMinor = SumNetTransfers(transfers);
        var remainingAfterRefund = Math.Max(0, baseCapturedMinor - alreadyRefundedMinor - refundAmount);
        var reversalNeeded = Math.Max(0, netTransferredMinor - remainingAfterRefund);
        long reversedTotal = 0;

        if (reversalNeeded > 0)
        {
            if (!rowCtx.Permits(CommerceStripeOperation.ReverseTransfer))
            {
                return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                    "Hold has paid transfers requiring reversal, but the current binding context cannot reverse transfers.",
                    AzoaErrorCodes.DependencyUnavailable);
            }

            var remainingToReverse = reversalNeeded;
            foreach (var transfer in transfers)
            {
                if (remainingToReverse <= 0)
                    break;
                var unreversed = Math.Max(0, transfer.AmountMinorUnits - transfer.AmountReversedMinorUnits);
                if (unreversed <= 0)
                    continue;

                var toReverse = Math.Min(unreversed, remainingToReverse);
                var revIntentId = ScopedIdempotencyKey("hold-rev", subProductId, trimmedHoldId, $"{trimmedKey}-{transfer.TransferId}");
                var revIdempotencyKey = ScopedIdempotencyKey("azoa-cx-hold-rev", subProductId, trimmedHoldId, $"{trimmedKey}-{transfer.TransferId}");
                var revCall = await stripeClient.ReverseTransferAsync(rowCtx, new CommerceReversalRequest(
                    TransferId: transfer.TransferId,
                    AmountMinorUnits: toReverse,
                    IntentId: revIntentId,
                    IdempotencyKey: revIdempotencyKey), ct);

                if (!revCall.Succeeded || revCall.Outcome?.Value is null)
                {
                    var reason = revCall.Refusal?.Message ?? revCall.Outcome?.Detail.Code ?? "transfer_reversal_failed";
                    var errHold = await TryUpdateHoldStateAsync(storedHold, rowCtx, pi, h =>
                    {
                        h.ChargeId = pi.LatestChargeId ?? h.ChargeId;
                        h.CapturedMinor = Math.Max(0, pi.AmountReceivedMinor);
                        h.RefundedMinor = alreadyRefundedMinor;
                        h.TransferredMinor = Math.Max(0, netTransferredMinor - reversedTotal);
                        h.LastError = SanitizeError($"transfer_reversal_failed:{reason}");
                        h.UpdatedAt = _clock.GetUtcNow();
                    }, ct);
                    if (errHold is not null)
                        await TryProjectHoldAsync(errHold, ct);
                    if (operatorAlerts is not null)
                    {
                        var reasonCode = SanitizeError(revCall.Outcome?.Detail.Code ?? "transfer_reversal_failed");
                        await operatorAlerts.SendAsync(new OperatorAlert(
                            Key: $"commerce-hold-reversal-failed:{subProductId}:{trimmedHoldId}",
                            Severity: "critical",
                            Title: "Commerce hold transfer reversal failed",
                            Summary: $"Transfer reversal failed before refund for hold '{trimmedHoldId}' in sub-product '{subProductId}' ({env}). Reason code: {reasonCode}."), ct);
                    }
                    return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                        $"Hold transfer reversal did not complete before refund: {reason}",
                        AzoaErrorCodes.DependencyUnavailable);
                }

                reversedTotal += revCall.Outcome.Value.Amount > 0 ? revCall.Outcome.Value.Amount : toReverse;
                remainingToReverse -= toReverse;
            }
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["azoa_rail"] = "goods",
            ["azoa_tenant"] = subProductId,
        };
        if (!string.IsNullOrWhiteSpace(request.Reason))
            metadata["reason"] = request.Reason.Trim();

        var refundIdempotencyKey = ScopedIdempotencyKey("azoa-cx-hold-ref", subProductId, trimmedHoldId, trimmedKey);
        var refundCall = await stripeClient.CreateRefundAsync(rowCtx, new CommerceRefundRequest(
            PaymentIntentId: trimmedHoldId,
            AmountMinor: refundAmount,
            OrderId: trimmedHoldId,
            RefundId: trimmedKey,
            IdempotencyKey: refundIdempotencyKey,
            Metadata: metadata), ct);
        if (!refundCall.Succeeded || refundCall.Outcome?.Value is null)
        {
            var reason = refundCall.Refusal?.Message ?? refundCall.Outcome?.Detail.Code ?? "hold_refund_failed";
            var errHold = await TryUpdateHoldStateAsync(storedHold, rowCtx, pi, h =>
            {
                h.ChargeId = pi.LatestChargeId ?? h.ChargeId;
                h.CapturedMinor = Math.Max(0, pi.AmountReceivedMinor);
                h.RefundedMinor = alreadyRefundedMinor;
                h.TransferredMinor = Math.Max(0, netTransferredMinor - reversedTotal);
                h.LastError = SanitizeError(reason);
                h.UpdatedAt = _clock.GetUtcNow();
            }, ct);
            if (errHold is not null)
                await TryProjectHoldAsync(errHold, ct);
            return AZOAResult<RefundCommerceHoldResponse>.FailureWithCode(
                $"Hold refund did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var refund = refundCall.Outcome.Value;
        var totalRefunded = alreadyRefundedMinor + refund.AmountMinor;
        var nextStatus = totalRefunded >= baseCapturedMinor ? "refunded" : "partially_refunded";
        var updatedHold = await TryUpdateHoldStateAsync(storedHold, rowCtx, pi, h =>
        {
            h.ChargeId = pi.LatestChargeId ?? h.ChargeId;
            h.CapturedMinor = Math.Max(0, pi.AmountReceivedMinor);
            h.RefundedMinor = totalRefunded;
            h.TransferredMinor = Math.Max(0, netTransferredMinor - reversedTotal);
            h.Status = nextStatus;
            h.LastError = null;
            h.UpdatedAt = _clock.GetUtcNow();
        }, ct);
        if (updatedHold is not null)
            await TryProjectHoldAsync(updatedHold, ct);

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

        var trimmedHoldId = holdId.Trim();
        var rowCtxResult = await ResolveRowContextAsync<PayoutCommerceHoldResponse>(subProductId, trimmedHoldId, env, allowTail: false, ct);
        if (rowCtxResult.Error is not null)
            return rowCtxResult.Error;
        var rowCtx = rowCtxResult.Context!;
        var storedHold = rowCtxResult.StoredHold;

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

        // C-4: Require non-empty latest charge id so every hold payout is source_transaction-backed.
        if (string.IsNullOrWhiteSpace(pi.LatestChargeId))
        {
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                "Hold charge id is missing; cannot issue a source-backed payout transfer.",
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
        var transferGroup = ResolveTransferGroup(storedHold, pi, trimmedHoldId);
        var intentTag = ScopedIdempotencyKey("hold-payout", subProductId, trimmedHoldId, trimmedKey);
        var idempotencyKey = ScopedIdempotencyKey("azoa-cx-hold-payout-v2", subProductId, trimmedHoldId, trimmedKey);

        // C-4: Query existing transfers and refunds before issuing any new transfer.
        var transfersCall = await stripeClient.ListTransfersByGroupAsync(rowCtx, transferGroup, ct);
        if (!transfersCall.Succeeded || transfersCall.Outcome?.Value is null || transfersCall.Outcome.Value.HasMore)
        {
            var reason = transfersCall.Refusal?.Message ?? transfersCall.Outcome?.Detail.Code ?? "transfer_list_unavailable";
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                $"Could not verify existing transfers for hold: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var refundsCall = await stripeClient.ListRefundsByPaymentIntentAsync(rowCtx, trimmedHoldId, ct);
        if (!refundsCall.Succeeded || refundsCall.Outcome?.Value is null || refundsCall.Outcome.Value.HasMore)
        {
            var reason = refundsCall.Refusal?.Message ?? refundsCall.Outcome?.Detail.Code ?? "refund_list_unavailable";
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                $"Could not verify existing refunds for hold: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var existingTransfers = transfersCall.Outcome.Value.Transfers;
        var refundedMinor = SumActiveRefunds(refundsCall.Outcome.Value.Refunds);
        var netTransferredMinor = SumNetTransfers(existingTransfers);

        // C-4: Find-first adoption for exact matching (destination, amount, source_transaction, intentTag).
        var adopted = existingTransfers.FirstOrDefault(t =>
            string.Equals(t.Destination, payeeResolution.StripeAccountId, StringComparison.Ordinal)
            && t.AmountMinorUnits == request.AmountMinor
            && string.Equals(t.SourceTransaction, pi.LatestChargeId, StringComparison.Ordinal)
            && string.Equals(t.IntentId, intentTag, StringComparison.Ordinal));
        if (adopted is not null)
        {
            var adoptedHold = await TryUpdateHoldStateAsync(storedHold, rowCtx, pi, h =>
            {
                h.ChargeId = pi.LatestChargeId;
                h.CapturedMinor = Math.Max(0, pi.AmountReceivedMinor);
                h.RefundedMinor = refundedMinor;
                h.TransferredMinor = netTransferredMinor;
                h.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, trimmedPayeeId);
                h.TransferGroup = transferGroup;
                h.LastError = null;
                h.UpdatedAt = _clock.GetUtcNow();
            }, ct);
            if (adoptedHold is not null)
                await TryProjectHoldAsync(adoptedHold, ct);

            return AZOAResult<PayoutCommerceHoldResponse>.Success(new PayoutCommerceHoldResponse(
                TransferId: adopted.TransferId,
                HoldId: trimmedHoldId,
                PayeeId: trimmedPayeeId,
                AmountMinor: request.AmountMinor,
                Currency: pi.Currency,
                Status: "paid"));
        }

        var remainingTransferable = Math.Max(0, maxTransfer - refundedMinor - netTransferredMinor);
        if (request.AmountMinor > remainingTransferable)
        {
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                "Payout amount exceeds the net remaining transferable hold balance.",
                AzoaErrorCodes.InvalidRequest);
        }

        // I6: Fail-closed unit-rail liability ceiling check. Hold payouts are source_transaction-backed,
        // so both available and pending balances in the hold's currency count toward platform headroom.
        if (moneyOptions is not null)
        {
            var ceiling = moneyOptions.Value.UnitLiabilityCeilingMinor;
            if (ceiling is null or < 0)
            {
                return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                    "UnitLiabilityCeilingMinor must be explicitly configured as a non-negative integer before sending payouts.",
                    CommercePayoutService.UnitLiabilityCeilingUnsetCode);
            }

            if (string.Equals(rowCtx.Mode, CommerceModes.Broker, StringComparison.Ordinal))
            {
                var nodeResolution = await resolver.ResolveNodeAsync(env, CommerceNodeCommand.BalanceCheck, ct);
                if (!nodeResolution.Resolved)
                {
                    return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                        nodeResolution.Refusal?.Message ?? "Node balance check unavailable.",
                        AzoaErrorCodes.DependencyUnavailable);
                }

                var balanceCall = await stripeClient.GetBalanceAsync(nodeResolution.Context!, ct);
                if (!balanceCall.Succeeded || balanceCall.Outcome?.Value is null)
                {
                    return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                        "Unable to verify platform balance prior to hold payout.",
                        AzoaErrorCodes.DependencyUnavailable);
                }

                var bal = balanceCall.Outcome.Value;
                var availableMinor = bal.Available
                    .Where(e => string.Equals(e.Currency, pi.Currency, StringComparison.OrdinalIgnoreCase))
                    .Sum(e => e.AmountMinor);
                var pendingMinor = bal.Pending
                    .Where(e => string.Equals(e.Currency, pi.Currency, StringComparison.OrdinalIgnoreCase))
                    .Sum(e => e.AmountMinor);
                var headroom = availableMinor + pendingMinor - ceiling.Value;
                if (headroom < request.AmountMinor)
                {
                    return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                        $"Platform balance headroom ({headroom}) after liability ceiling ({ceiling.Value}) is below hold payout amount ({request.AmountMinor}).",
                        CommercePayoutService.InsufficientBalanceCode);
                }
            }
        }

        var transferCall = await stripeClient.CreateTransferAsync(rowCtx, new CommerceTransferRequest(
            IntentId: intentTag,
            ConnectedAccountId: payeeResolution.StripeAccountId!,
            AmountMinorUnits: request.AmountMinor,
            Currency: pi.Currency,
            TransferGroup: transferGroup,
            IdempotencyKey: idempotencyKey,
            SourceTransaction: pi.LatestChargeId), ct);
        if (!transferCall.Succeeded || transferCall.Outcome?.Value is null)
        {
            var reason = transferCall.Refusal?.Message ?? transferCall.Outcome?.Detail.Code ?? "hold_payout_failed";
            var errHold = await TryUpdateHoldStateAsync(storedHold, rowCtx, pi, h =>
            {
                h.ChargeId = pi.LatestChargeId;
                h.CapturedMinor = Math.Max(0, pi.AmountReceivedMinor);
                h.RefundedMinor = refundedMinor;
                h.TransferredMinor = netTransferredMinor;
                h.LastError = SanitizeError(reason);
                h.UpdatedAt = _clock.GetUtcNow();
            }, ct);
            if (errHold is not null)
                await TryProjectHoldAsync(errHold, ct);
            return AZOAResult<PayoutCommerceHoldResponse>.FailureWithCode(
                $"Hold payout did not complete: {reason}",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var transfer = transferCall.Outcome.Value;
        var updatedHold = await TryUpdateHoldStateAsync(storedHold, rowCtx, pi, h =>
        {
            h.ChargeId = pi.LatestChargeId;
            h.CapturedMinor = Math.Max(0, pi.AmountReceivedMinor);
            h.RefundedMinor = refundedMinor;
            h.TransferredMinor = netTransferredMinor + request.AmountMinor;
            h.PayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, trimmedPayeeId);
            h.TransferGroup = transferGroup;
            h.Status = MapHoldStatus(pi.Status);
            h.LastError = null;
            h.UpdatedAt = _clock.GetUtcNow();
        }, ct);
        if (updatedHold is not null)
            await TryProjectHoldAsync(updatedHold, ct);

        return AZOAResult<PayoutCommerceHoldResponse>.Success(new PayoutCommerceHoldResponse(
            TransferId: transfer.TransferId,
            HoldId: trimmedHoldId,
            PayeeId: trimmedPayeeId,
            AmountMinor: request.AmountMinor,
            Currency: pi.Currency,
            Status: "paid"));
    }

    private async Task<(CommerceStripeContext? Context, CommerceHold? StoredHold, AZOAResult<T>? Error)> ResolveRowContextAsync<T>(
        string subProductId, string holdId, string env, bool allowTail, CancellationToken ct)
    {
        var storedHold = await store.GetHoldAsync(holdId, ct);
        if (storedHold is not null)
        {
            if (!string.Equals(storedHold.SubProductId, subProductId, StringComparison.Ordinal)
                || !string.Equals(storedHold.Environment, env, StringComparison.Ordinal))
            {
                return (null, null, AZOAResult<T>.FailureWithCode("Hold not found.", AzoaErrorCodes.NotFound));
            }

            var bindingRow = new CommerceBindingRow(storedHold.BindingId, storedHold.SubProductId, storedHold.Environment);
            var row = await resolver.ResolveForRowAsync(bindingRow, ct);
            if (row.Resolved)
                return (row.Context!, storedHold, null);

            if (allowTail && row.Refusal?.Code == CommerceCredentialRefusalCode.BindingNotActive)
            {
                var tail = await resolver.ResolveForTailAsync(
                    bindingRow,
                    new CommerceParentRow(CommerceHold.SchemaNameConst, storedHold.Id, storedHold.PaymentIntentId),
                    CommerceTailKind.Refund,
                    ct);
                if (tail.Resolved)
                    return (tail.Context!, storedHold, null);
                return (null, storedHold, AZOAResult<T>.FailureWithCode(
                    tail.Refusal?.Message ?? "No eligible binding for hold.",
                    AzoaErrorCodes.DependencyUnavailable));
            }

            return (null, storedHold, AZOAResult<T>.FailureWithCode(
                row.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable));
        }

        // Legacy fallback when no durable commerce_hold row exists yet.
        var newWork = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!newWork.Resolved)
        {
            return (null, null, AZOAResult<T>.FailureWithCode(
                newWork.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable));
        }

        var fallbackRow = await resolver.ResolveForRowAsync(
            new CommerceBindingRow(newWork.Context!.BindingId, subProductId, env), ct);
        if (!fallbackRow.Resolved)
        {
            return (null, null, AZOAResult<T>.FailureWithCode(
                fallbackRow.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable));
        }

        return (fallbackRow.Context!, null, null);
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

        // H-1: Only active payees may receive holds or payouts (reject invited, held, suspended, offboarded, etc.).
        if (!string.Equals(payee.Status, "active", StringComparison.Ordinal))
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

    private async Task TryPersistNewHoldAsync(CommerceHold holdRow, CancellationToken ct)
    {
        try
        {
            await store.TryCreateHoldAsync(holdRow, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to persist new commerce_hold row {HoldId}: {ErrorType}", holdRow.Id, ex.GetType().Name);
        }
    }

    private async Task<CommerceHold?> TryUpdateHoldStateAsync(
        CommerceHold? storedHold,
        CommerceStripeContext ctx,
        CommercePaymentIntentResult pi,
        Action<CommerceHold> mutate,
        CancellationToken ct)
    {
        if (storedHold is null)
            return null;

        try
        {
            var expectedVersion = storedHold.Version;
            var updated = new CommerceHold
            {
                Id = storedHold.Id,
                BrokerId = storedHold.BrokerId,
                SubProductId = storedHold.SubProductId,
                Environment = storedHold.Environment,
                BindingId = storedHold.BindingId,
                StripeAccountId = string.IsNullOrWhiteSpace(storedHold.StripeAccountId) ? ctx.StripeAccountId : storedHold.StripeAccountId,
                ExternalReferenceId = storedHold.ExternalReferenceId,
                PaymentIntentId = storedHold.PaymentIntentId,
                ChargeId = pi.LatestChargeId ?? storedHold.ChargeId,
                CustomerId = storedHold.CustomerId,
                AmountMinor = storedHold.AmountMinor > 0 ? storedHold.AmountMinor : pi.AmountMinor,
                CapturedMinor = storedHold.CapturedMinor,
                RefundedMinor = storedHold.RefundedMinor,
                TransferredMinor = storedHold.TransferredMinor,
                Currency = string.IsNullOrWhiteSpace(storedHold.Currency) ? pi.Currency : storedHold.Currency,
                Status = storedHold.Status,
                PayeeId = storedHold.PayeeId,
                HolonId = storedHold.HolonId,
                TransferGroup = string.IsNullOrWhiteSpace(storedHold.TransferGroup) ? TransferGroupForHold(pi.Id) : storedHold.TransferGroup,
                LastError = storedHold.LastError,
                Version = expectedVersion + 1,
                CreatedAt = storedHold.CreatedAt,
                UpdatedAt = storedHold.UpdatedAt,
                ExpiresAt = storedHold.ExpiresAt,
            };
            mutate(updated);
            await store.TryUpdateHoldAsync(updated, expectedVersion, ct);
            return updated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to update commerce_hold row {HoldId}: {ErrorType}", storedHold.Id, ex.GetType().Name);
            return null;
        }
    }

    private async Task TryProjectHoldAsync(CommerceHold hold, CancellationToken ct)
    {
        if (holonProjector is null)
            return;

        try
        {
            await holonProjector.ProjectEscrowHoldAsync(new CommerceEscrowHoldProjection(
                BrokerId: hold.BrokerId,
                SubProductId: hold.SubProductId,
                Environment: hold.Environment,
                HoldId: hold.Id,
                PaymentIntentId: hold.PaymentIntentId,
                ExternalReferenceId: hold.ExternalReferenceId,
                AmountMinor: hold.AmountMinor,
                Currency: hold.Currency,
                Status: hold.Status,
                PayeeId: hold.PayeeId,
                CapturedMinor: hold.CapturedMinor,
                RefundedMinor: hold.RefundedMinor,
                TransferredMinor: hold.TransferredMinor), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to project CommerceEscrowHold holon for hold {HoldId}: {ErrorType}", hold.Id, ex.GetType().Name);
        }
    }

    private static string ResolveTransferGroup(CommerceHold? storedHold, CommercePaymentIntentResult pi, string holdId)
    {
        if (!string.IsNullOrWhiteSpace(storedHold?.TransferGroup))
            return storedHold.TransferGroup;
        if (!string.IsNullOrWhiteSpace(pi.TransferGroup))
            return pi.TransferGroup;
        return TransferGroupForHold(holdId);
    }

    private static string TransferGroupForHold(string holdId) => $"azoa-hold-{holdId}";

    private static long SumActiveRefunds(IReadOnlyList<CommerceRefundResult> refunds)
        => refunds
            .Where(r => !string.Equals(r.Status, "failed", StringComparison.Ordinal)
                        && !string.Equals(r.Status, "canceled", StringComparison.Ordinal))
            .Sum(r => Math.Max(0, r.AmountMinor));

    private static long SumNetTransfers(IReadOnlyList<AZOA.WebAPI.Providers.Stripe.StripeTransfer> transfers)
        => transfers.Sum(t => Math.Max(0, t.AmountMinorUnits - t.AmountReversedMinorUnits));

    private static string MapHoldStatus(string stripeStatus) => stripeStatus switch
    {
        "succeeded" => "captured",
        "requires_payment_method"
        or "requires_confirmation"
        or "requires_action"
        or "processing"
        or "requires_capture"
        or "captured"
        or "partially_refunded"
        or "refunded"
        or "canceled"
        or "disputed"
        or "failed" => stripeStatus,
        _ => "failed",
    };

    private static string ScopedIdempotencyKey(string prefix, string subProductId, string holdId, string callerKey)
    {
        var raw = $"{prefix}-{subProductId}-{holdId}-{callerKey}";
        if (raw.Length <= 200)
            return raw;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..32];
        var shortPrefix = prefix.Length > 40 ? prefix[..40] : prefix;
        return $"{shortPrefix}-{hash}";
    }

    private static string SanitizeError(string message)
    {
        var trimmed = message.Trim();
        return trimmed.Length <= 200 ? trimmed : trimmed[..200];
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
