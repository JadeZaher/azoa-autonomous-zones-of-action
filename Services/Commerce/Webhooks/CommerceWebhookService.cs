// SPDX-License-Identifier: UNLICENSED

using System.Text.Json;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Providers.Stripe.Ownership;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Ownership;
using SurrealForge.Client;

namespace AZOA.WebAPI.Services.Commerce.Webhooks;

/// <summary>Outcome disposition of one inbound commerce webhook delivery.</summary>
public enum CommerceWebhookDisposition
{
    Processed,
    DuplicateProcessed,
    IgnoredWrongMode,
    QuarantinedForeign,
    Ignored,
    InvalidSignature,
    BadRequest,
    SecretsNotConfigured,
    RetryableError,
}

/// <summary>Result returned by <see cref="CommerceWebhookService.HandleAsync"/>.</summary>
public sealed record CommerceWebhookOutcome(CommerceWebhookDisposition Disposition, string? EventId = null, string? Detail = null);

/// <summary>
/// Verifies, deduplicates, checks own-row ownership (I16), re-fetches authoritative state server-side (I9),
/// quarantines foreign objects, and dispatches verified commerce webhook events to matching sinks.
/// </summary>
public sealed class CommerceWebhookService
{
    private readonly ICommerceCredentialResolver _resolver;
    private readonly ICommerceStripeClient _stripeClient;
    private readonly IStripeObjectOwnership _ownership;
    private readonly ICommerceWebhookStore _webhookStore;
    private readonly CommerceForeignObjectRecorder _foreignRecorder;
    private readonly IReadOnlyList<ICommerceWebhookEventSink> _sinks;
    private readonly ILogger<CommerceWebhookService> _logger;
    private readonly TimeProvider _clock;
    private readonly CommerceNodeKeyBreaker? _breaker;
    private readonly ICommerceMoneyStore? _moneyStore;

    public CommerceWebhookService(
        ICommerceCredentialResolver resolver,
        ICommerceStripeClient stripeClient,
        IStripeObjectOwnership ownership,
        ICommerceWebhookStore webhookStore,
        CommerceForeignObjectRecorder foreignRecorder,
        IEnumerable<ICommerceWebhookEventSink> sinks,
        ILogger<CommerceWebhookService> logger,
        TimeProvider? clock = null,
        CommerceNodeKeyBreaker? breaker = null,
        ICommerceMoneyStore? moneyStore = null)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _stripeClient = stripeClient ?? throw new ArgumentNullException(nameof(stripeClient));
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        _webhookStore = webhookStore ?? throw new ArgumentNullException(nameof(webhookStore));
        _foreignRecorder = foreignRecorder ?? throw new ArgumentNullException(nameof(foreignRecorder));
        _sinks = (sinks ?? throw new ArgumentNullException(nameof(sinks))).ToArray();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _clock = clock ?? TimeProvider.System;
        _breaker = breaker;
        _moneyStore = moneyStore;
    }

    public async Task<CommerceWebhookOutcome> HandleAsync(
        string environment,
        CommerceBrokerEndpoint endpoint,
        string rawBody,
        string? signatureHeader,
        CancellationToken ct = default)
    {
        if (environment is not ("test" or "live"))
            return new(CommerceWebhookDisposition.BadRequest, Detail: "Unsupported environment.");

        // Step 1 (fail-closed): never skip signature verification when no secrets are configured.
        var secrets = _resolver.BrokerWebhookSecrets(environment, endpoint);
        if (secrets.Count == 0)
        {
            _logger.LogError(
                "A commerce webhook arrived for environment {Environment} endpoint {Endpoint} with no signing secrets configured.",
                environment, endpoint);
            return new(CommerceWebhookDisposition.SecretsNotConfigured, Detail: "Webhook signing secrets are not configured.");
        }

        // Step 2: verify against every configured secret (current + previous during rotation).
        var now = _clock.GetUtcNow();
        var validSignature = false;
        var lastVerdict = StripeSignatureVerdict.NotConfigured;
        foreach (var secret in secrets)
        {
            var verdict = StripeWebhookSignature.Verify(
                rawBody, signatureHeader, secret, now, StripeWebhookSignature.DefaultTolerance);
            lastVerdict = verdict;
            if (verdict == StripeSignatureVerdict.Valid)
                validSignature = true;
        }

        if (!validSignature)
        {
            _breaker?.ReportSignatureFailure(environment);
            _logger.LogWarning(
                "A commerce webhook failed signature verification for environment {Environment} endpoint {Endpoint}: {Verdict}.",
                environment, endpoint, lastVerdict);
            return new(CommerceWebhookDisposition.InvalidSignature, Detail: "Invalid signature.");
        }

        // Step 3: parse envelope and enforce account/connect endpoint separation.
        var envelope = CommerceStripeEventEnvelope.TryParse(rawBody);
        if (envelope is null)
        {
            _logger.LogWarning("A signed commerce webhook could not be parsed.");
            return new(CommerceWebhookDisposition.BadRequest, Detail: "Malformed event envelope.");
        }

        var isConnectEvent = !string.IsNullOrWhiteSpace(envelope.ProviderAccountId);
        if (endpoint == CommerceBrokerEndpoint.Connect && !isConnectEvent)
        {
            _logger.LogWarning("A signed account-scoped event arrived on the connect webhook endpoint and was rejected.");
            return new(CommerceWebhookDisposition.BadRequest, envelope.EventId, "Account event on connect endpoint.");
        }

        if (endpoint == CommerceBrokerEndpoint.Account && isConnectEvent)
        {
            _logger.LogWarning("A signed connect-scoped event arrived on the account webhook endpoint and was rejected.");
            return new(CommerceWebhookDisposition.BadRequest, envelope.EventId, "Connect event on account endpoint.");
        }

        // Step 4: resolve node context and inbox account key.
        var nodeResolution = await _resolver.ResolveNodeAsync(environment, CommerceNodeCommand.WebhookRefetchBeforeOwnership, ct);
        var stripeAccountId = endpoint == CommerceBrokerEndpoint.Connect
            ? envelope.ProviderAccountId!.Trim()
            : nodeResolution.Context?.StripeAccountId;

        // Step 5: wrong-mode check. Record idempotently when account id is known and return 202.
        var expectedLivemode = string.Equals(environment, "live", StringComparison.Ordinal);
        if (envelope.Livemode != expectedLivemode)
        {
            _logger.LogError(
                "A commerce webhook event {EventId} with livemode={Livemode} arrived on environment {Environment}; ignored_wrong_mode.",
                envelope.EventId, envelope.Livemode, environment);

            if (!string.IsNullOrWhiteSpace(stripeAccountId))
            {
                var wrongModeRow = CreateInboxRow(environment, stripeAccountId, envelope, CommerceWebhookStatuses.IgnoredWrongMode, now);
                var wrongModeAdmit = await _webhookStore.AdmitAsync(wrongModeRow, ct);
                if (wrongModeAdmit.IsError)
                {
                    _logger.LogError(
                        "Failed to record ignored_wrong_mode inbox row for {EventId}: {Message}",
                        envelope.EventId, wrongModeAdmit.Message);
                    return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, wrongModeAdmit.Message);
                }
            }

            return new(CommerceWebhookDisposition.IgnoredWrongMode, envelope.EventId);
        }

        // Step 6: require resolved node context for server-side re-fetches.
        if (!nodeResolution.Resolved || nodeResolution.Context is null)
        {
            _logger.LogError(
                "Could not resolve commerce node context for webhook {EventId} ({Environment}): {Code} {Message}",
                envelope.EventId, environment, nodeResolution.Refusal?.Code, nodeResolution.Refusal?.Message);
            return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, nodeResolution.Refusal?.Message);
        }

        var nodeCtx = nodeResolution.Context;
        stripeAccountId = endpoint == CommerceBrokerEndpoint.Connect
            ? envelope.ProviderAccountId!.Trim()
            : nodeCtx.StripeAccountId;

        // Step 7: inbox idempotency keyed on (environment, stripe_account_id, stripe_event_id).
        var admission = await _webhookStore.AdmitAsync(
            CreateInboxRow(environment, stripeAccountId, envelope, CommerceWebhookStatuses.Received, now), ct);
        if (admission.IsError || admission.Result is null)
        {
            _logger.LogError("Could not admit commerce webhook event {EventId}: {Message}", envelope.EventId, admission.Message);
            return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, admission.Message);
        }

        var inboxRow = admission.Result.Event;
        if (!admission.Result.Admitted)
        {
            if (string.Equals(inboxRow.Status, CommerceWebhookStatuses.Processed, StringComparison.Ordinal))
                return new(CommerceWebhookDisposition.DuplicateProcessed, envelope.EventId);
            if (string.Equals(inboxRow.Status, CommerceWebhookStatuses.IgnoredWrongMode, StringComparison.Ordinal)
                || string.Equals(inboxRow.Status, CommerceWebhookStatuses.QuarantinedForeign, StringComparison.Ordinal))
                return new(CommerceWebhookDisposition.Ignored, envelope.EventId);
        }

        // Step 8: extract only object identifiers and safe hint keys (never trust amounts or statuses from webhook JSON).
        var refs = ParseObjectReferences(rawBody, envelope);
        var effectivePaymentIntentId = refs.PaymentIntentId;
        CommerceCheckoutSessionResult? checkoutSession = null;
        CommercePaymentIntentResult? paymentIntent = null;
        CommercePlatformAccountDiagnostics? accountDiagnostics = null;

        if (string.Equals(envelope.EventType, "checkout.session.completed", StringComparison.Ordinal))
        {
            var sessionId = refs.CheckoutSessionId;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                _logger.LogWarning("Commerce webhook {EventId} (checkout.session.completed) carried no session id.", envelope.EventId);
                return await FinalizeAsync(inboxRow.Id, CommerceWebhookStatuses.IgnoredWrongMode, CommerceWebhookDisposition.Ignored, envelope.EventId, ct);
            }

            var sessionCall = await _stripeClient.GetCheckoutSessionAsync(nodeCtx, sessionId, ct);
            if (!sessionCall.Succeeded || sessionCall.Outcome?.Value is null)
            {
                _logger.LogWarning(
                    "Could not re-fetch Checkout Session {SessionId} for webhook {EventId}.",
                    sessionId, envelope.EventId);
                await TryMarkFailedAsync(inboxRow.Id, ct);
                return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, "Failed to re-fetch Checkout Session.");
            }

            var fetchedSession = sessionCall.Outcome.Value;
            if (fetchedSession.Livemode != expectedLivemode)
            {
                _logger.LogError(
                    "Server-fetched Checkout Session {SessionId} had livemode={Livemode} on environment {Environment}.",
                    sessionId, fetchedSession.Livemode, environment);
                return await FinalizeAsync(
                    inboxRow.Id, CommerceWebhookStatuses.IgnoredWrongMode, CommerceWebhookDisposition.IgnoredWrongMode, envelope.EventId, ct);
            }

            effectivePaymentIntentId = fetchedSession.PaymentIntentId ?? refs.PaymentIntentId;
            var owns = await _webhookStore.OwnsCheckoutSessionAsync(environment, stripeAccountId, sessionId, effectivePaymentIntentId, ct);
            if (owns.IsError)
            {
                _logger.LogError(
                    "Ownership lookup failed for Checkout Session {SessionId} ({EventId}): {Message}",
                    sessionId, envelope.EventId, owns.Message);
                return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, owns.Message);
            }

            if (!owns.Result)
            {
                if (LooksLikePendingGoodsSession(fetchedSession.Metadata))
                {
                    _logger.LogWarning(
                        "Checkout Session {SessionId} ({EventId}) carries goods claim/order metadata but is not yet linked to a local row; requesting retry.",
                        sessionId, envelope.EventId);
                    await TryMarkFailedAsync(inboxRow.Id, ct);
                    return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, "Checkout Session ownership row not yet committed.");
                }

                var quarantined = await _foreignRecorder.RecordAsync(
                    environment, stripeAccountId, refs.ObjectType ?? "checkout.session", sessionId, refs.Hints, ct);
                if (quarantined.IsError)
                {
                    _logger.LogError(
                        "Failed to record foreign Checkout Session {SessionId} ({EventId}): {Message}",
                        sessionId, envelope.EventId, quarantined.Message);
                    return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, quarantined.Message);
                }

                return await FinalizeAsync(
                    inboxRow.Id, CommerceWebhookStatuses.QuarantinedForeign, CommerceWebhookDisposition.QuarantinedForeign, envelope.EventId, ct);
            }

            checkoutSession = fetchedSession;
        }
        else if (IsOwnershipGatedPaymentEvent(envelope.EventType))
        {
            var owned = await _ownership.IsGoodsOwnedAsync(environment, stripeAccountId, refs.PaymentIntentId, ct);
            if (owned.IsError)
            {
                _logger.LogError(
                    "Ownership lookup failed for event {EventId} ({EventType}): {Message}",
                    envelope.EventId, envelope.EventType, owned.Message);
                return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, owned.Message);
            }

            if (!owned.Result)
            {
                var foreignId = refs.PaymentIntentId ?? refs.ObjectId ?? envelope.EventId;
                var quarantined = await _foreignRecorder.RecordAsync(
                    environment, stripeAccountId, refs.ObjectType ?? "unknown", foreignId, refs.Hints, ct);
                if (quarantined.IsError)
                {
                    _logger.LogError(
                        "Failed to record foreign object {ObjectId} ({EventId}): {Message}",
                        foreignId, envelope.EventId, quarantined.Message);
                    return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, quarantined.Message);
                }

                return await FinalizeAsync(
                    inboxRow.Id, CommerceWebhookStatuses.QuarantinedForeign, CommerceWebhookDisposition.QuarantinedForeign, envelope.EventId, ct);
            }

            if (string.IsNullOrWhiteSpace(refs.PaymentIntentId))
            {
                // Keep non-PI events strictly quarantined above.
            }
            else
            {
                var piCall = await _stripeClient.GetPaymentIntentAsync(nodeCtx, refs.PaymentIntentId, ct);
                if (!piCall.Succeeded || piCall.Outcome?.Value is null)
                {
                    _logger.LogWarning(
                        "Could not re-fetch PaymentIntent {PaymentIntentId} for webhook {EventId}.",
                        refs.PaymentIntentId, envelope.EventId);
                    await TryMarkFailedAsync(inboxRow.Id, ct);
                    return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, "Failed to re-fetch PaymentIntent.");
                }

                var fetchedPi = piCall.Outcome.Value;
                if (fetchedPi.Livemode != expectedLivemode)
                {
                    _logger.LogError(
                        "Server-fetched PaymentIntent {PaymentIntentId} had livemode={Livemode} on environment {Environment}.",
                        refs.PaymentIntentId, fetchedPi.Livemode, environment);
                    return await FinalizeAsync(
                        inboxRow.Id, CommerceWebhookStatuses.IgnoredWrongMode, CommerceWebhookDisposition.IgnoredWrongMode, envelope.EventId, ct);
                }

                paymentIntent = fetchedPi;
            }
        }
        else if (IsOwnershipGatedSubscriptionEvent(envelope.EventType))
        {
            var subOwnership = _ownership as ICommerceSubscriptionOwnership;
            var owned = subOwnership is null
                ? AZOAResult<bool>.Success(false)
                : await subOwnership.IsSubscriptionOwnedAsync(environment, stripeAccountId, refs.SubscriptionId, ct);
            if (owned.IsError)
            {
                _logger.LogError(
                    "Subscription ownership lookup failed for event {EventId} ({EventType}): {Message}",
                    envelope.EventId, envelope.EventType, owned.Message);
                return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, owned.Message);
            }

            if (!owned.Result)
            {
                var foreignId = refs.SubscriptionId ?? refs.ObjectId ?? envelope.EventId;
                var quarantined = await _foreignRecorder.RecordAsync(
                    environment, stripeAccountId, refs.ObjectType ?? "subscription", foreignId, refs.Hints, ct);
                if (quarantined.IsError)
                {
                    _logger.LogError(
                        "Failed to record foreign subscription object {ObjectId} ({EventId}): {Message}",
                        foreignId, envelope.EventId, quarantined.Message);
                    return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, quarantined.Message);
                }

                return await FinalizeAsync(
                    inboxRow.Id, CommerceWebhookStatuses.QuarantinedForeign, CommerceWebhookDisposition.QuarantinedForeign, envelope.EventId, ct);
            }
        }
        else if (string.Equals(envelope.EventType, "transfer.reversed", StringComparison.Ordinal))
        {
            var transferOwned = await IsTransferOwnedAsync(environment, stripeAccountId, refs.TransferId, refs.TransferGroup, ct);
            if (transferOwned.IsError)
            {
                _logger.LogError(
                    "Transfer ownership lookup failed for event {EventId} ({EventType}): {Message}",
                    envelope.EventId, envelope.EventType, transferOwned.Message);
                return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, transferOwned.Message);
            }

            if (!transferOwned.Result)
            {
                var foreignId = refs.TransferId ?? refs.ObjectId ?? envelope.EventId;
                var quarantined = await _foreignRecorder.RecordAsync(
                    environment, stripeAccountId, refs.ObjectType ?? "transfer", foreignId, refs.Hints, ct);
                if (quarantined.IsError)
                {
                    _logger.LogError(
                        "Failed to record foreign transfer object {ObjectId} ({EventId}): {Message}",
                        foreignId, envelope.EventId, quarantined.Message);
                    return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, quarantined.Message);
                }

                return await FinalizeAsync(
                    inboxRow.Id, CommerceWebhookStatuses.QuarantinedForeign, CommerceWebhookDisposition.QuarantinedForeign, envelope.EventId, ct);
            }
        }
        else if (string.Equals(envelope.EventType, "account.updated", StringComparison.Ordinal)
                 && !string.IsNullOrWhiteSpace(refs.ConnectedAccountId))
        {
            var diagCall = await _stripeClient.GetConnectedAccountDiagnosticsAsync(nodeCtx, refs.ConnectedAccountId, ct);
            if (!diagCall.Succeeded || diagCall.Outcome?.Value is null)
            {
                _logger.LogWarning(
                    "Could not re-fetch connected account diagnostics for {AccountId} ({EventId}).",
                    refs.ConnectedAccountId, envelope.EventId);
                await TryMarkFailedAsync(inboxRow.Id, ct);
                return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, "Failed to re-fetch connected account.");
            }

            accountDiagnostics = diagCall.Outcome.Value;
        }

        // Step 9: dispatch to all matching sinks.
        var verified = new VerifiedCommerceWebhookEvent(
            EventId: envelope.EventId,
            EventType: envelope.EventType,
            Environment: environment,
            StripeAccountId: stripeAccountId,
            Livemode: envelope.Livemode,
            PaymentIntentId: effectivePaymentIntentId,
            CheckoutSessionId: refs.CheckoutSessionId,
            ConnectedAccountId: refs.ConnectedAccountId,
            ChargeId: refs.ChargeId,
            RefundId: refs.RefundId,
            TransferId: refs.TransferId,
            ObjectId: refs.ObjectId,
            Hints: refs.Hints,
            CheckoutSession: checkoutSession,
            PaymentIntent: paymentIntent,
            AccountDiagnostics: accountDiagnostics,
            ReceivedAt: inboxRow.ReceivedAt,
            PlatformAccountId: nodeCtx.StripeAccountId,
            SubscriptionId: refs.SubscriptionId,
            InvoiceId: refs.InvoiceId,
            DisputeId: refs.DisputeId,
            ObjectStatus: refs.ObjectStatus,
            ObjectAmountMinor: refs.ObjectAmountMinor,
            ObjectReason: refs.ObjectReason,
            TransferGroup: refs.TransferGroup);

        foreach (var sink in _sinks)
        {
            if (!sink.Handles(envelope.EventType))
                continue;

            CommerceWebhookHandleResult result;
            try
            {
                result = await sink.HandleAsync(verified, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Commerce webhook sink {Sink} threw while handling {EventId} ({EventType}).",
                    sink.GetType().Name, envelope.EventId, envelope.EventType);
                await TryMarkFailedAsync(inboxRow.Id, ct);
                return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, "Sink execution failed.");
            }

            if (result.Retryable)
            {
                _logger.LogWarning(
                    "Commerce webhook sink {Sink} requested retry for {EventId} ({EventType}): {Message}",
                    sink.GetType().Name, envelope.EventId, envelope.EventType, result.Message);
                await TryMarkFailedAsync(inboxRow.Id, ct);
                return new(CommerceWebhookDisposition.RetryableError, envelope.EventId, result.Message);
            }
        }

        return await FinalizeAsync(inboxRow.Id, CommerceWebhookStatuses.Processed, CommerceWebhookDisposition.Processed, envelope.EventId, ct);
    }

    private async Task<CommerceWebhookOutcome> FinalizeAsync(
        string recordId, string status, CommerceWebhookDisposition disposition, string eventId, CancellationToken ct)
    {
        var updated = await _webhookStore.UpdateStatusAsync(recordId, status, ct);
        if (updated.IsError)
        {
            _logger.LogError(
                "Could not update commerce webhook event {EventId} to {Status}: {Message}",
                eventId, status, updated.Message);
            return new(CommerceWebhookDisposition.RetryableError, eventId, updated.Message);
        }

        return new(disposition, eventId);
    }

    private async Task TryMarkFailedAsync(string recordId, CancellationToken ct)
    {
        var updated = await _webhookStore.UpdateStatusAsync(recordId, CommerceWebhookStatuses.Failed, ct);
        if (updated.IsError)
            _logger.LogWarning("Could not mark commerce webhook record {RecordId} as failed: {Message}", recordId, updated.Message);
    }

    private static bool LooksLikePendingGoodsSession(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
            return false;

        if (!metadata.TryGetValue("azoa_rail", out var rail)
            || !string.Equals(rail?.Trim(), "goods", StringComparison.OrdinalIgnoreCase))
            return false;

        var hasClaimId = metadata.TryGetValue("azoa_claim_id", out var claimId) && !string.IsNullOrWhiteSpace(claimId);
        var hasOrderId = metadata.TryGetValue("azoa_order_id", out var orderId) && !string.IsNullOrWhiteSpace(orderId);
        var hasSubIntentId = metadata.TryGetValue("azoa_subscription_intent_id", out var subIntentId) && !string.IsNullOrWhiteSpace(subIntentId);
        return hasClaimId || hasOrderId || hasSubIntentId;
    }

    private static bool IsOwnershipGatedPaymentEvent(string eventType) =>
        string.Equals(eventType, "charge.refunded", StringComparison.Ordinal)
        || eventType.StartsWith("charge.dispute.", StringComparison.Ordinal)
        || eventType.StartsWith("payment_intent.", StringComparison.Ordinal);

    private static bool IsOwnershipGatedSubscriptionEvent(string eventType) =>
        eventType.StartsWith("customer.subscription.", StringComparison.Ordinal)
        || eventType.StartsWith("invoice.", StringComparison.Ordinal);

    private static CommerceWebhookEvent CreateInboxRow(
        string environment, string stripeAccountId, CommerceStripeEventEnvelope envelope, string status, DateTimeOffset now) =>
        new()
        {
            Id = SurrealCommerceWebhookStore.RecordIdFor(environment, stripeAccountId, envelope.EventId),
            Environment = environment,
            StripeAccountId = stripeAccountId,
            StripeEventId = envelope.EventId,
            EventType = envelope.EventType,
            Status = status,
            ReceivedAt = now,
        };

    private async Task<AZOAResult<bool>> IsTransferOwnedAsync(
        string environment, string stripeAccountId, string? transferId, string? transferGroup, CancellationToken ct)
    {
        if (_moneyStore is null)
            return AZOAResult<bool>.Success(false);

        try
        {
            if (!string.IsNullOrWhiteSpace(transferGroup)
                && transferGroup.StartsWith("azoa-hold-", StringComparison.Ordinal))
            {
                var holdId = transferGroup["azoa-hold-".Length..];
                if (!string.IsNullOrWhiteSpace(holdId))
                {
                    var hold = await _moneyStore.GetHoldAsync(holdId, ct);
                    if (hold is not null
                        && string.Equals(hold.Environment, environment, StringComparison.Ordinal)
                        && string.Equals(hold.StripeAccountId, stripeAccountId, StringComparison.Ordinal))
                    {
                        return AZOAResult<bool>.Success(true);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(transferGroup)
                || !string.IsNullOrWhiteSpace(transferId))
            {
                var instKeyFromGroup = !string.IsNullOrWhiteSpace(transferGroup)
                    && transferGroup.StartsWith("inst:", StringComparison.Ordinal)
                        ? transferGroup["inst:".Length..]
                        : null;

                var instructions = await _moneyStore.ListAllPayoutInstructionsAsync(ct);
                var matched = instructions.Any(i =>
                    string.Equals(i.Environment, environment, StringComparison.Ordinal)
                    && string.Equals(i.StripeAccountId, stripeAccountId, StringComparison.Ordinal)
                    && ((!string.IsNullOrWhiteSpace(transferId)
                            && string.Equals(i.StripeTransferId, transferId, StringComparison.Ordinal))
                        || (!string.IsNullOrWhiteSpace(instKeyFromGroup)
                            && string.Equals(
                                CommerceRecordIds.KeyOf(PayoutInstruction.SchemaNameConst, i.Id),
                                instKeyFromGroup,
                                StringComparison.Ordinal))));
                if (matched)
                    return AZOAResult<bool>.Success(true);
            }

            return AZOAResult<bool>.Success(false);
        }
        catch (SurrealStatementException ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "Commerce transfer ownership read failed.");
        }
        catch (InvalidOperationException ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "Commerce transfer ownership read failed.");
        }
        catch (TimeoutException ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "Commerce transfer ownership read failed.");
        }
        catch (HttpRequestException ex)
        {
            return new AZOAResult<bool>().CaptureException(ex, "Commerce transfer ownership read failed.");
        }
    }

    private static EventObjectReferences ParseObjectReferences(string rawBody, CommerceStripeEventEnvelope envelope)
    {
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        string? chargeId = envelope.ChargeId;
        string? refundId = null;
        string? transferId = null;
        string? subscriptionId = null;
        string? invoiceId = null;
        string? disputeId = null;
        string? objectStatus = null;
        long? objectAmountMinor = null;
        string? objectReason = null;
        string? transferGroup = null;
        string? connectedAccountId = envelope.ProviderAccountId;
        var objectId = envelope.ObjectId;
        var objectType = envelope.ObjectType;
        var checkoutSessionId = envelope.CheckoutSessionId;
        var paymentIntentId = envelope.PaymentIntentId;

        try
        {
            using var document = JsonDocument.Parse(rawBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("object", out var obj)
                && obj.ValueKind == JsonValueKind.Object)
            {
                objectId ??= ReadString(obj, "id");
                objectType ??= ReadString(obj, "object");

                if (string.Equals(objectType, "checkout.session", StringComparison.Ordinal))
                    checkoutSessionId ??= objectId;
                if (string.Equals(objectType, "payment_intent", StringComparison.Ordinal))
                    paymentIntentId ??= objectId;
                else
                    paymentIntentId ??= ReadString(obj, "payment_intent");

                if (string.Equals(objectType, "charge", StringComparison.Ordinal))
                    chargeId ??= objectId;
                else
                    chargeId ??= ReadString(obj, "charge");

                if (string.Equals(objectType, "refund", StringComparison.Ordinal))
                    refundId = objectId;

                if (string.Equals(objectType, "transfer", StringComparison.Ordinal))
                    transferId = objectId;
                else
                    transferId = ReadString(obj, "transfer");

                if (string.Equals(objectType, "dispute", StringComparison.Ordinal))
                    disputeId = objectId;

                if (string.Equals(objectType, "invoice", StringComparison.Ordinal))
                    invoiceId = objectId;

                if (string.Equals(objectType, "subscription", StringComparison.Ordinal))
                    subscriptionId = objectId;
                else
                {
                    subscriptionId = ReadString(obj, "subscription");
                    if (string.IsNullOrWhiteSpace(subscriptionId)
                        && obj.TryGetProperty("parent", out var parent)
                        && parent.ValueKind == JsonValueKind.Object
                        && parent.TryGetProperty("subscription_details", out var subDetails)
                        && subDetails.ValueKind == JsonValueKind.Object)
                    {
                        subscriptionId = ReadString(subDetails, "subscription");
                    }
                }

                if (string.Equals(objectType, "account", StringComparison.Ordinal))
                    connectedAccountId = objectId ?? connectedAccountId;

                objectStatus = ReadString(obj, "status");
                objectReason = ReadString(obj, "reason");
                objectAmountMinor = string.Equals(envelope.EventType, "charge.refunded", StringComparison.Ordinal)
                    ? ReadInt64(obj, "amount_refunded") ?? ReadInt64(obj, "amount") ?? ReadInt64(obj, "amount_paid")
                    : ReadInt64(obj, "amount") ?? ReadInt64(obj, "amount_refunded") ?? ReadInt64(obj, "amount_paid");

                transferGroup = ReadString(obj, "transfer_group");
                if (!string.IsNullOrWhiteSpace(transferGroup)
                    && CommerceForeignObjectRecorder.AllowedHintKeys.Contains("transfer_group"))
                {
                    hints["transfer_group"] = TrimHint(transferGroup);
                }

                if (obj.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in CommerceForeignObjectRecorder.AllowedHintKeys)
                    {
                        var value = ReadString(metadata, key);
                        if (!string.IsNullOrWhiteSpace(value))
                            hints[key] = TrimHint(value);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Envelope already parsed; fall back to envelope correlation ids.
        }

        return new(
            objectId,
            objectType,
            paymentIntentId,
            checkoutSessionId,
            connectedAccountId,
            chargeId,
            refundId,
            transferId,
            subscriptionId,
            invoiceId,
            disputeId,
            objectStatus,
            objectAmountMinor,
            objectReason,
            transferGroup,
            hints);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? ReadInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var parsed)
            ? parsed
            : null;

    private static string TrimHint(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= CommerceForeignObjectRecorder.MaxHintValueLength
            ? trimmed
            : trimmed[..CommerceForeignObjectRecorder.MaxHintValueLength];
    }

    private sealed record CommerceStripeEventEnvelope(
        string EventId,
        string EventType,
        bool Livemode,
        string? ProviderAccountId,
        string? ObjectId,
        string? ObjectType,
        string? CheckoutSessionId,
        string? PaymentIntentId,
        string? ChargeId)
    {
        public static CommerceStripeEventEnvelope? TryParse(string rawBody)
        {
            if (string.IsNullOrWhiteSpace(rawBody))
                return null;

            try
            {
                using var document = JsonDocument.Parse(rawBody);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return null;

                var eventId = ReadString(root, "id");
                var eventType = ReadString(root, "type");
                if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(eventType))
                    return null;

                JsonElement dataObject = default;
                var hasObject = root.TryGetProperty("data", out var data)
                    && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty("object", out dataObject)
                    && dataObject.ValueKind == JsonValueKind.Object;

                var objectId = hasObject ? ReadString(dataObject, "id") : null;
                var objectType = hasObject ? ReadString(dataObject, "object") : null;
                var isSession = string.Equals(objectType, "checkout.session", StringComparison.Ordinal);
                var isCharge = string.Equals(objectType, "charge", StringComparison.Ordinal);
                var isPaymentIntent = string.Equals(objectType, "payment_intent", StringComparison.Ordinal);
                var paymentIntentId = hasObject
                    ? (isPaymentIntent ? objectId : ReadString(dataObject, "payment_intent"))
                    : null;

                return new CommerceStripeEventEnvelope(
                    EventId: eventId,
                    EventType: eventType,
                    Livemode: root.TryGetProperty("livemode", out var livemode)
                        && livemode.ValueKind == JsonValueKind.True,
                    ProviderAccountId: ReadString(root, "account"),
                    ObjectId: objectId,
                    ObjectType: objectType,
                    CheckoutSessionId: isSession ? objectId : null,
                    PaymentIntentId: paymentIntentId,
                    ChargeId: isCharge ? objectId : null);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private sealed record EventObjectReferences(
        string? ObjectId,
        string? ObjectType,
        string? PaymentIntentId,
        string? CheckoutSessionId,
        string? ConnectedAccountId,
        string? ChargeId,
        string? RefundId,
        string? TransferId,
        string? SubscriptionId,
        string? InvoiceId,
        string? DisputeId,
        string? ObjectStatus,
        long? ObjectAmountMinor,
        string? ObjectReason,
        string? TransferGroup,
        IReadOnlyDictionary<string, string> Hints);
}
