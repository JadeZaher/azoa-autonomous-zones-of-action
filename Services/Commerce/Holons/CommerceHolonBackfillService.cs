// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Registration;
using SurrealForge.Client;

namespace AZOA.WebAPI.Services.Commerce.Holons;

/// <summary>Counts produced by one idempotent commerce holon backfill run.</summary>
public sealed record CommerceHolonBackfillResult(
    int BrokersProjected,
    int SubProductsProjected,
    int PayeesProjected,
    int HoldsProjected,
    int SubscriptionsProjected,
    int Errors);

/// <summary>
/// Idempotently projects existing commerce brokers, sub-products, payees, holds, and subscriptions
/// into protected <c>Commerce*</c> holons, links, and native graph edges.
/// </summary>
public sealed class CommerceHolonBackfillService(
    ICommerceMoneyStore store,
    ICommerceHolonProjector projector,
    ILogger<CommerceHolonBackfillService>? logger = null)
{
    public async Task<CommerceHolonBackfillResult> BackfillAsync(
        string? environmentFilter = null,
        CancellationToken ct = default)
    {
        var normalizedFilter = string.IsNullOrWhiteSpace(environmentFilter)
            ? null
            : environmentFilter.Trim().ToLowerInvariant();
        if (normalizedFilter is not null and not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            throw new ArgumentException("Environment filter must be 'test', 'live', or omitted.", nameof(environmentFilter));

        var brokersProjected = 0;
        var subProductsProjected = 0;
        var payeesProjected = 0;
        var holdsProjected = 0;
        var subscriptionsProjected = 0;
        var errors = 0;

        var projectedBrokers = new HashSet<(string BrokerId, string Environment)>();
        var subProducts = await store.ListAllSubProductsAsync(500, ct);

        foreach (var subProduct in subProducts)
        {
            var bindings = await store.ListBindingsBySubProductAsync(subProduct.SubProductId, ct);
            var eligibleBindings = bindings
                .Where(b => b.State is "active" or "draining"
                            && (normalizedFilter is null || string.Equals(b.Environment, normalizedFilter, StringComparison.Ordinal)))
                .ToList();

            var caps = CommerceSubProductService.ReadCapabilities(subProduct);

            foreach (var binding in eligibleBindings)
            {
                var brokerKey = (binding.StripeAccountId, binding.Environment);
                if (projectedBrokers.Add(brokerKey))
                {
                    if (await TryRunAsync(
                            () => projector.ProjectBrokerAsync(new CommerceBrokerProjection(
                                BrokerId: binding.StripeAccountId,
                                Environment: binding.Environment,
                                StripeAccountId: binding.StripeAccountId), ct),
                            $"broker '{binding.StripeAccountId}' ({binding.Environment})",
                            ct))
                    {
                        brokersProjected++;
                    }
                    else
                    {
                        errors++;
                    }
                }

                if (await TryRunAsync(
                        () => projector.ProjectSubProductAsync(new CommerceSubProductProjection(
                            BrokerId: binding.StripeAccountId,
                            SubProductId: subProduct.SubProductId,
                            Environment: binding.Environment,
                            LifecycleState: subProduct.State,
                            IdentityTenantId: subProduct.IdentityTenantId,
                            StatementDescriptorSuffix: caps.StatementDescriptorSuffix), ct),
                        $"sub-product '{subProduct.SubProductId}' ({binding.Environment})",
                        ct))
                {
                    subProductsProjected++;
                }
                else
                {
                    errors++;
                }

                var payees = await store.ListPayeesByScopeAsync(subProduct.SubProductId, binding.Environment, 500, ct);
                foreach (var payee in payees)
                {
                    var payeeKey = CommerceRecordIds.KeyOf(CommercePayee.SchemaNameConst, payee.Id);
                    if (await TryRunAsync(
                            () => projector.ProjectPayeeAsync(new CommercePayeeProjection(
                                BrokerId: binding.StripeAccountId,
                                PayeeId: payeeKey,
                                Environment: binding.Environment,
                                SubProductId: payee.SubProductId,
                                Subject: payee.Subject,
                                Kind: payee.Kind,
                                Status: payee.Status,
                                ConnectedAccountId: payee.ConnectedAccountId), ct),
                            $"payee '{payeeKey}' ({binding.Environment})",
                            ct))
                    {
                        payeesProjected++;
                    }
                    else
                    {
                        errors++;
                    }
                }

                var holds = await store.ListHoldsByScopeAsync(subProduct.SubProductId, binding.Environment, 1000, ct);
                foreach (var hold in holds)
                {
                    if (await TryRunAsync(
                            () => projector.ProjectEscrowHoldAsync(new CommerceEscrowHoldProjection(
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
                                TransferredMinor: hold.TransferredMinor), ct),
                            $"hold '{hold.Id}' ({binding.Environment})",
                            ct))
                    {
                        holdsProjected++;
                    }
                    else
                    {
                        errors++;
                    }
                }

                var subscriptions = await store.ListSubscriptionsByScopeAsync(subProduct.SubProductId, binding.Environment, 1000, ct);
                foreach (var sub in subscriptions)
                {
                    if (await TryRunAsync(
                            () => projector.ProjectSubscriptionAsync(new CommerceSubscriptionProjection(
                                BrokerId: sub.BrokerId,
                                SubProductId: sub.SubProductId,
                                Environment: sub.Environment,
                                SubscriptionId: sub.Id,
                                ExternalReferenceId: sub.ExternalReferenceId,
                                AmountMinor: sub.AmountMinor,
                                Currency: sub.Currency,
                                Status: sub.Status,
                                StripeSubscriptionId: sub.StripeSubscriptionId,
                                StripeCheckoutSessionId: sub.StripeCheckoutSessionId,
                                PayeeId: sub.PayeeId,
                                CancelAtPeriodEnd: sub.CancelAtPeriodEnd), ct),
                            $"subscription '{sub.Id}' ({binding.Environment})",
                            ct))
                    {
                        subscriptionsProjected++;
                    }
                    else
                    {
                        errors++;
                    }
                }
            }
        }

        return new CommerceHolonBackfillResult(
            BrokersProjected: brokersProjected,
            SubProductsProjected: subProductsProjected,
            PayeesProjected: payeesProjected,
            HoldsProjected: holdsProjected,
            SubscriptionsProjected: subscriptionsProjected,
            Errors: errors);
    }

    private async Task<bool> TryRunAsync(Func<Task<CommerceHolonProjectionResult>> action, string description, CancellationToken ct)
    {
        try
        {
            await action();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            logger?.LogWarning("Skipped holon backfill for {Description}: {Message}", description, ex.Message);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            logger?.LogWarning("Skipped holon backfill for {Description}: {Message}", description, ex.Message);
            return false;
        }
        catch (SurrealStatementException ex)
        {
            logger?.LogWarning("Skipped holon backfill for {Description}: {Message}", description, ex.Message);
            return false;
        }
        catch (TimeoutException ex)
        {
            logger?.LogWarning("Skipped holon backfill for {Description}: {Message}", description, ex.Message);
            return false;
        }
        catch (HttpRequestException ex)
        {
            logger?.LogWarning("Skipped holon backfill for {Description}: {Message}", description, ex.Message);
            return false;
        }
    }
}
