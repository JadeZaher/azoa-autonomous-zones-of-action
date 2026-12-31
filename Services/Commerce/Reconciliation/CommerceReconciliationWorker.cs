// SPDX-License-Identifier: UNLICENSED

using System.Text.Json;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Payouts;
using AZOA.WebAPI.Services.Notifications;
using SurrealForge.Client;

namespace AZOA.WebAPI.Services.Commerce.Reconciliation;

/// <summary>
/// Periodically reconciles expired open holds and stuck <c>sending</c> payout instructions across commerce
/// sub-products in <c>test</c> and <c>live</c> environments.
/// </summary>
/// <remarks>
/// The shipped <c>commerce_hold.status</c> SCHEMAFULL assertion does not include <c>"expired"</c>.
/// Expired uncaptured holds are persisted as <c>Status = "canceled"</c> with <c>LastError = "expired"</c>,
/// matching Stripe's terminal state for expired manual-capture PaymentIntents.
/// </remarks>
public sealed class CommerceReconciliationWorker(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<CommerceReconciliationWorker> logger,
    TimeProvider? clock = null) : BackgroundService
{
    public const string EnabledConfigKey = "Commerce:Reconciliation:Enabled";
    public const string IntervalMinutesConfigKey = "Commerce:Reconciliation:IntervalMinutes";
    public const string HoldExpiredCallbackType = "commerce.hold.expired";

    private static readonly string[] Environments = [CommerceEnvironments.Test, CommerceEnvironments.Live];
    private static readonly TimeSpan StuckSendingThreshold = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StuckSendingAlertThreshold = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalMinutes = Math.Clamp(configuration.GetValue(IntervalMinutesConfigKey, 5), 1, 60);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!configuration.GetValue(EnabledConfigKey, true))
                continue;

            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                logger.LogError(ex, "Commerce reconciliation pass failed; the next pass will retry.");
            }
            catch (SurrealStatementException ex)
            {
                logger.LogError(ex, "Commerce reconciliation pass hit a storage error; the next pass will retry.");
            }
            catch (HttpRequestException ex)
            {
                logger.LogError(ex, "Commerce reconciliation pass hit a network error; the next pass will retry.");
            }
            catch (TimeoutException ex)
            {
                logger.LogError(ex, "Commerce reconciliation pass timed out; the next pass will retry.");
            }
            catch (JsonException ex)
            {
                logger.LogError(ex, "Commerce reconciliation pass hit a JSON error; the next pass will retry.");
            }
            catch (TaskCanceledException ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Commerce reconciliation pass timed out waiting on I/O; the next pass will retry.");
            }
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ICommerceMoneyStore>();
        var resolver = scope.ServiceProvider.GetRequiredService<ICommerceCredentialResolver>();
        var stripeClient = scope.ServiceProvider.GetRequiredService<ICommerceStripeClient>();
        var payoutService = scope.ServiceProvider.GetService<CommercePayoutService>();
        var holonProjector = scope.ServiceProvider.GetService<ICommerceHolonProjector>();
        var callbackDispatcher = scope.ServiceProvider.GetService<ICommercePartnerCallbackDispatcher>();
        var operatorAlerts = scope.ServiceProvider.GetService<IOperatorAlertSink>();

        var now = _clock.GetUtcNow();
        var subProducts = await store.ListAllSubProductsAsync(200, ct);

        foreach (var subProduct in subProducts)
        {
            var bindings = await store.ListBindingsBySubProductAsync(subProduct.SubProductId, ct);

            foreach (var env in Environments)
            {
                await ReconcileExpiredHoldsAsync(
                    subProduct.SubProductId, env, now, store, resolver, stripeClient, holonProjector, callbackDispatcher, ct);

                var envBindings = bindings.Where(b => string.Equals(b.Environment, env, StringComparison.Ordinal)).ToList();
                foreach (var binding in envBindings)
                {
                    await ReconcileStuckPayoutsAsync(
                        subProduct.SubProductId, env, binding, now, store, resolver, stripeClient, payoutService, operatorAlerts, ct);
                }
            }
        }
    }

    private async Task ReconcileExpiredHoldsAsync(
        string subProductId,
        string env,
        DateTimeOffset now,
        ICommerceMoneyStore store,
        ICommerceCredentialResolver resolver,
        ICommerceStripeClient stripeClient,
        ICommerceHolonProjector? holonProjector,
        ICommercePartnerCallbackDispatcher? callbackDispatcher,
        CancellationToken ct)
    {
        var holds = await store.ListHoldsByScopeAsync(subProductId, env, 200, ct);
        var expiredCandidates = holds
            .Where(h => h.Status is "requires_payment_method" or "requires_capture"
                        && h.ExpiresAt is not null
                        && h.ExpiresAt < now)
            .ToList();

        foreach (var hold in expiredCandidates)
        {
            try
            {
                var rowResolution = await resolver.ResolveForRowAsync(
                    new CommerceBindingRow(hold.BindingId, hold.SubProductId, env), ct);
                if (!rowResolution.Resolved || rowResolution.Context is null)
                    continue;

                var piCall = await stripeClient.GetPaymentIntentAsync(rowResolution.Context, hold.PaymentIntentId, ct);
                if (!piCall.Succeeded || piCall.Outcome?.Value is null)
                    continue;

                var piStatus = piCall.Outcome.Value.Status;
                var shouldExpire = piStatus is "canceled"
                                   or "requires_payment_method"
                                   or "requires_capture"
                                   or "requires_confirmation"
                                   or "requires_action";
                if (!shouldExpire)
                    continue;

                var updated = CloneHold(hold, now);
                updated.Status = "canceled";
                updated.LastError = "expired";

                var applied = await store.TryUpdateHoldAsync(updated, hold.Version, ct);
                if (!applied)
                    continue;

                updated.Version = hold.Version + 1;

                if (holonProjector is not null)
                    await TryProjectHoldAsync(holonProjector, updated, ct);

                if (callbackDispatcher is not null)
                {
                    await callbackDispatcher.DispatchAsync(new CommercePartnerCallbackEvent(
                        updated.SubProductId,
                        updated.Environment,
                        HoldExpiredCallbackType,
                        $"{HoldExpiredCallbackType}:{updated.Id}",
                        new
                        {
                            holdId = updated.Id,
                            paymentIntentId = updated.PaymentIntentId,
                            externalReferenceId = updated.ExternalReferenceId,
                            amountMinor = updated.AmountMinor,
                            currency = updated.Currency,
                            status = "expired",
                        }), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Hold expiration reconciliation failed for hold {HoldId}.", hold.Id);
            }
            catch (SurrealStatementException ex)
            {
                logger.LogWarning(ex, "Hold expiration storage update failed for hold {HoldId}.", hold.Id);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Hold expiration network call failed for hold {HoldId}.", hold.Id);
            }
            catch (TimeoutException ex)
            {
                logger.LogWarning(ex, "Hold expiration timed out for hold {HoldId}.", hold.Id);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Hold expiration request timed out for hold {HoldId}.", hold.Id);
            }
        }
    }

    private async Task ReconcileStuckPayoutsAsync(
        string subProductId,
        string env,
        CommerceCredentialBinding binding,
        DateTimeOffset now,
        ICommerceMoneyStore store,
        ICommerceCredentialResolver resolver,
        ICommerceStripeClient stripeClient,
        CommercePayoutService? payoutService,
        IOperatorAlertSink? operatorAlerts,
        CancellationToken ct)
    {
        var canonicalBindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, binding.Id);
        var instructions = await store.ListPayoutInstructionsByScopeAsync(subProductId, env, canonicalBindingId, ct);
        var stuck = instructions
            .Where(i => string.Equals(i.Status, "sending", StringComparison.Ordinal)
                        && i.CreatedAt < now - StuckSendingThreshold)
            .ToList();

        if (stuck.Count == 0)
            return;

        var rowResolution = await resolver.ResolveForRowAsync(
            new CommerceBindingRow(canonicalBindingId, subProductId, env), ct);
        if (!rowResolution.Resolved || rowResolution.Context is null)
            return;

        foreach (var instruction in stuck)
        {
            var instKey = CommerceRecordIds.KeyOf(PayoutInstruction.SchemaNameConst, instruction.Id);
            var transferGroup = "inst:" + instKey;

            try
            {
                var listCall = await stripeClient.ListTransfersByGroupAsync(rowResolution.Context, transferGroup, ct);
                if (listCall.Succeeded && listCall.Outcome?.Value is { HasMore: false } list)
                {
                    var found = list.Transfers.FirstOrDefault(t => string.Equals(t.IntentId, instKey, StringComparison.Ordinal));
                    if (found is not null)
                    {
                        if (payoutService is not null)
                            await payoutService.SettleFoundTransferAsync(instruction, found.TransferId, ct);
                        else
                            await store.UpdatePayoutInstructionAsync(instKey, "paid", found.TransferId, ct);
                        continue;
                    }
                }

                if (instruction.CreatedAt < now - StuckSendingAlertThreshold && operatorAlerts is not null)
                {
                    await operatorAlerts.SendAsync(new OperatorAlert(
                        Key: $"commerce-payout-stuck:{subProductId}:{instKey}",
                        Severity: "critical",
                        Title: "Commerce payout stuck in sending",
                        Summary: $"Payout instruction '{instKey}' for sub-product '{subProductId}' ({env}) has remained in 'sending' for over 30 minutes without a matching Stripe transfer."), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Payout reconciliation failed for instruction {InstructionId}.", instKey);
            }
            catch (SurrealStatementException ex)
            {
                logger.LogWarning(ex, "Payout reconciliation storage error for instruction {InstructionId}.", instKey);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Payout reconciliation network error for instruction {InstructionId}.", instKey);
            }
            catch (TimeoutException ex)
            {
                logger.LogWarning(ex, "Payout reconciliation timed out for instruction {InstructionId}.", instKey);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Payout reconciliation request timed out for instruction {InstructionId}.", instKey);
            }
        }
    }

    private async Task TryProjectHoldAsync(ICommerceHolonProjector holonProjector, CommerceHold hold, CancellationToken ct)
    {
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
        catch (InvalidOperationException ex)
        {
            logger.LogWarning("Failed to project expired hold holon {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (SurrealStatementException ex)
        {
            logger.LogWarning("Failed to project expired hold holon {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (TimeoutException ex)
        {
            logger.LogWarning("Timed out projecting expired hold holon {HoldId}: {Message}", hold.Id, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Network failure projecting expired hold holon {HoldId}: {Message}", hold.Id, ex.Message);
        }
    }

    private static CommerceHold CloneHold(CommerceHold source, DateTimeOffset now) => new()
    {
        Id = source.Id,
        BrokerId = source.BrokerId,
        SubProductId = source.SubProductId,
        Environment = source.Environment,
        BindingId = source.BindingId,
        StripeAccountId = source.StripeAccountId,
        ExternalReferenceId = source.ExternalReferenceId,
        PaymentIntentId = source.PaymentIntentId,
        ChargeId = source.ChargeId,
        CustomerId = source.CustomerId,
        AmountMinor = source.AmountMinor,
        CapturedMinor = source.CapturedMinor,
        RefundedMinor = source.RefundedMinor,
        TransferredMinor = source.TransferredMinor,
        Currency = source.Currency,
        Status = source.Status,
        PayeeId = source.PayeeId,
        HolonId = source.HolonId,
        TransferGroup = source.TransferGroup,
        LastError = source.LastError,
        Version = source.Version,
        CreatedAt = source.CreatedAt,
        UpdatedAt = now,
        ExpiresAt = source.ExpiresAt,
    };
}
