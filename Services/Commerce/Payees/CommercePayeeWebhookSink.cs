// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Holons;

namespace AZOA.WebAPI.Services.Commerce.Payees;

/// <summary>Updates stored connected-account capability status when verified <c>account.updated</c> webhooks arrive.</summary>
public sealed class CommercePayeeWebhookSink(
    ICommercePayeeStore store,
    ICommercePartnerCallbackDispatcher? callbackDispatcher = null,
    ILogger<CommercePayeeWebhookSink>? logger = null,
    ICommerceHolonProjector? holonProjector = null,
    ICommerceMoneyStore? moneyStore = null) : ICommerceWebhookEventSink
{
    public const string AccountUpdatedEventType = "account.updated";
    public const string PayeeUpdatedEventType = "commerce.payee.updated";

    public bool Handles(string eventType)
        => string.Equals(eventType, AccountUpdatedEventType, StringComparison.Ordinal);

    public async Task<CommerceWebhookHandleResult> HandleAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
    {
        if (!Handles(evt.EventType))
            return CommerceWebhookHandleResult.Ignored;

        if (evt.AccountDiagnostics is null || string.IsNullOrWhiteSpace(evt.ConnectedAccountId))
            return CommerceWebhookHandleResult.Ignored;

        var platformAccountId = string.IsNullOrWhiteSpace(evt.PlatformAccountId)
            ? evt.StripeAccountId
            : evt.PlatformAccountId;

        var account = await store.FindConnectedAccountByStripeIdAsync(
            evt.Environment, platformAccountId, evt.ConnectedAccountId, ct);
        if (account is null)
            return CommerceWebhookHandleResult.Ignored;

        var (ready, capabilityStatus, reason) = CommercePayeeReadiness.EvaluateAccount(evt.AccountDiagnostics);
        if (!string.Equals(account.CapabilityStatus, capabilityStatus, StringComparison.Ordinal))
            await store.UpdateConnectedAccountCapabilityStatusAsync(account.Id, capabilityStatus, ct);

        if (holonProjector is not null)
            await TryProjectPayeesAsync(platformAccountId, account.Id, evt.EventId, ct);

        if (callbackDispatcher is not null)
            await EmitPayeeUpdatedCallbacksAsync(evt, account.Id, account.Hold, ready, reason, ct);

        return CommerceWebhookHandleResult.Ok;
    }

    private async Task TryProjectPayeesAsync(
        string platformAccountId,
        string connectedAccountId,
        string eventId,
        CancellationToken ct)
    {
        IReadOnlyList<CommercePayee> payees;
        try
        {
            payees = await store.ListPayeesByConnectedAccountAsync(connectedAccountId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Failed to list payees for holon projection on webhook event {EventId}: {ErrorType}", eventId, ex.GetType().Name);
            return;
        }

        foreach (var payee in payees)
        {
            try
            {
                var hangUnderSubProduct = false;
                if (moneyStore is not null && !string.IsNullOrWhiteSpace(payee.BindingId))
                {
                    var binding = await moneyStore.GetBindingAsync(payee.BindingId, ct);
                    hangUnderSubProduct = binding is not null
                        && string.Equals(binding.Mode, CommerceModes.OwnKeys, StringComparison.Ordinal);
                }

                var payeeKey = CommercePayeeId.PayeeKeyOf(payee.Id) ?? payee.Id;
                await holonProjector!.ProjectPayeeAsync(new CommercePayeeProjection(
                    BrokerId: platformAccountId,
                    PayeeId: payeeKey,
                    Environment: payee.Environment,
                    SubProductId: payee.SubProductId,
                    Subject: payee.Subject,
                    Kind: payee.Kind,
                    Status: payee.Status,
                    ConnectedAccountId: payee.ConnectedAccountId,
                    HangUnderSubProduct: hangUnderSubProduct), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger?.LogWarning("Failed to project CommercePayee holon on webhook event {EventId}: {ErrorType}", eventId, ex.GetType().Name);
            }
        }
    }

    private async Task EmitPayeeUpdatedCallbacksAsync(
        VerifiedCommerceWebhookEvent evt,
        string connectedAccountId,
        bool accountHold,
        bool accountReady,
        string accountReason,
        CancellationToken ct)
    {
        IReadOnlyList<CommercePayee> payees;
        try
        {
            payees = await store.ListPayeesByConnectedAccountAsync(connectedAccountId, ct);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to list payees for callback emission on webhook event {EventId}.", evt.EventId);
            return;
        }

        foreach (var payee in payees)
        {
            var payeeKey = CommercePayeeId.PayeeKeyOf(payee.Id) ?? payee.Id;
            var isActive = string.Equals(payee.Status, "active", StringComparison.Ordinal);
            var readyToReceive = accountReady && isActive && !accountHold;
            var readinessReason = !isActive
                ? $"payee_{payee.Status}"
                : accountHold
                    ? "connected_account_held"
                    : accountReason;

            try
            {
                await callbackDispatcher!.DispatchAsync(
                    new CommercePartnerCallbackEvent(
                        payee.SubProductId,
                        payee.Environment,
                        PayeeUpdatedEventType,
                        $"{evt.EventId}:{payeeKey}",
                        new
                        {
                            payeeId = payeeKey,
                            subProductId = payee.SubProductId,
                            environment = payee.Environment,
                            subject = payee.Subject,
                            kind = payee.Kind,
                            status = payee.Status,
                            readyToReceive,
                            readinessReason,
                        }),
                    ct);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex,
                    "Failed to emit {CallbackEventType} callback for payee {PayeeId} on webhook event {EventId}.",
                    PayeeUpdatedEventType, payeeKey, evt.EventId);
            }
        }
    }
}
