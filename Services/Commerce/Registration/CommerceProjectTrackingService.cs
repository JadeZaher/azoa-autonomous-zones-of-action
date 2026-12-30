// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Ledger;

namespace AZOA.WebAPI.Services.Commerce.Registration;

public sealed record CommerceProjectBindingSummary(
    string BindingId,
    string Environment,
    string Mode,
    string State,
    string StripeAccountId,
    bool Compromised);

public sealed record CommerceProjectFundsSummary(
    string Environment,
    string BindingId,
    long ClearedMinor,
    long PendingMinor,
    long ReservedMinor,
    long ReversalShortfallMinor,
    long AvailableToSendMinor);

public sealed record CommerceProjectPayeeCounts(
    int SellerActiveCount,
    int SellerInvitedCount,
    int AffiliateActiveCount,
    int AffiliateInvitedCount);

public sealed record CommerceProjectSummary(
    string SubProductId,
    string? PlatformId,
    IReadOnlyList<string> EnabledRails,
    string State,
    string Circuit,
    IReadOnlyList<CommerceProjectBindingSummary> Bindings,
    IReadOnlyList<CommerceProjectFundsSummary> Funds,
    CommerceProjectPayeeCounts Payees,
    int OrderCount,
    int PayoutCount,
    long QuarantinedForeignCount);

public sealed record CommerceConnectReadinessResponse(
    string Environment,
    bool Configured,
    string? AccountId,
    string? Country,
    bool ChargesEnabled,
    bool PayoutsEnabled,
    bool DetailsSubmitted,
    string? CardPaymentsCapability,
    string? TransfersCapability,
    bool AccountWebhookConfigured,
    bool ConnectWebhookConfigured,
    long AvailableUsdMinor,
    long PendingUsdMinor,
    IReadOnlyList<string> Issues);

/// <summary>Operator read models for all commerce sub-products/projects and Connect readiness diagnostics.</summary>
public sealed class CommerceProjectTrackingService(
    ICommerceMoneyStore store,
    CommerceBalanceReader balanceReader,
    ICommerceCredentialResolver resolver,
    ICommerceStripeClient stripeClient)
{
    public async Task<AZOAResult<IReadOnlyList<CommerceProjectSummary>>> ListProjectsAsync(CancellationToken ct = default)
    {
        var subProducts = await store.ListSubProductsAsync(ct);
        var allBindings = await store.ListAllBindingsAsync(ct);
        var allPayees = await store.ListAllPayeesAsync(ct);
        var allOrders = await store.ListAllOrdersAsync(ct);
        var allInstructions = await store.ListAllPayoutInstructionsAsync(ct);
        var allForeign = await store.ListForeignObjectsAsync(ct);

        var summaries = new List<CommerceProjectSummary>(subProducts.Count);
        foreach (var sp in subProducts.OrderBy(s => s.SubProductId, StringComparer.Ordinal))
        {
            var caps = CommerceSubProductService.ReadCapabilities(sp);
            var bindings = allBindings
                .Where(b => string.Equals(b.SubProductId, sp.SubProductId, StringComparison.Ordinal))
                .OrderBy(b => b.Environment, StringComparer.Ordinal)
                .ThenBy(b => b.CreatedAt)
                .ToList();

            var bindingSummaries = bindings
                .Select(b => new CommerceProjectBindingSummary(
                    CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, b.Id),
                    b.Environment,
                    b.Mode,
                    b.State,
                    b.StripeAccountId,
                    b.Compromised))
                .ToList();

            var fundsSummaries = new List<CommerceProjectFundsSummary>(bindings.Count);
            foreach (var b in bindings)
            {
                var canonicalId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, b.Id);
                var bal = await balanceReader.ReadTenantSubBalanceAsync(sp.SubProductId, b.Environment, canonicalId, ct);
                fundsSummaries.Add(new CommerceProjectFundsSummary(
                    b.Environment,
                    canonicalId,
                    bal.ClearedMinor,
                    bal.PendingMinor,
                    bal.ReservedMinor,
                    bal.ReversalShortfallMinor,
                    bal.AvailableToSendMinor));
            }

            var spPayees = allPayees.Where(p => string.Equals(p.SubProductId, sp.SubProductId, StringComparison.Ordinal)).ToList();
            var payeeCounts = new CommerceProjectPayeeCounts(
                spPayees.Count(p => p.Kind == "seller" && p.Status == "active"),
                spPayees.Count(p => p.Kind == "seller" && p.Status == "invited"),
                spPayees.Count(p => p.Kind == "affiliate" && p.Status == "active"),
                spPayees.Count(p => p.Kind == "affiliate" && p.Status == "invited"));

            var orderCount = allOrders.Count(o => string.Equals(o.SubProductId, sp.SubProductId, StringComparison.Ordinal));
            var payoutCount = allInstructions.Count(i => string.Equals(i.SubProductId, sp.SubProductId, StringComparison.Ordinal));

            var scopedAccounts = bindings
                .Select(b => (b.Environment, b.StripeAccountId))
                .ToHashSet();
            var foreignCount = allForeign
                .Where(f => scopedAccounts.Contains((f.Environment, f.StripeAccountId)))
                .Sum(f => f.Count);

            summaries.Add(new CommerceProjectSummary(
                sp.SubProductId,
                caps.PlatformId,
                caps.EnabledRails,
                sp.State,
                sp.Circuit,
                bindingSummaries,
                fundsSummaries,
                payeeCounts,
                orderCount,
                payoutCount,
                foreignCount));
        }

        return AZOAResult<IReadOnlyList<CommerceProjectSummary>>.Success(summaries);
    }

    public async Task<AZOAResult<CommerceConnectReadinessResponse>> CheckConnectReadinessAsync(
        string environment, CancellationToken ct = default)
    {
        var env = environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
        {
            return AZOAResult<CommerceConnectReadinessResponse>.FailureWithCode(
                "Environment must be 'test' or 'live'.",
                AzoaErrorCodes.InvalidRequest);
        }

        var issues = new List<string>();
        var accountWebhookConfigured = resolver.BrokerWebhookSecrets(env, CommerceBrokerEndpoint.Account).Count > 0;
        var connectWebhookConfigured = resolver.BrokerWebhookSecrets(env, CommerceBrokerEndpoint.Connect).Count > 0;

        if (!accountWebhookConfigured)
            issues.Add($"Missing broker account webhook signing secret for environment '{env}'.");
        if (!connectWebhookConfigured)
            issues.Add($"Missing broker connect webhook signing secret for environment '{env}'.");

        var nodeResolution = await resolver.ResolveNodeAsync(env, CommerceNodeCommand.BalanceCheck, ct);
        if (!nodeResolution.Resolved)
        {
            issues.Add($"Broker node credentials unavailable for environment '{env}': {nodeResolution.Refusal?.Message}");
            return AZOAResult<CommerceConnectReadinessResponse>.Success(new CommerceConnectReadinessResponse(
                env,
                false,
                null,
                null,
                false,
                false,
                false,
                null,
                null,
                accountWebhookConfigured,
                connectWebhookConfigured,
                0,
                0,
                issues));
        }

        var ctx = nodeResolution.Context!;
        var accountCall = await stripeClient.GetPlatformAccountAsync(ctx, ct);
        if (!accountCall.Succeeded || accountCall.Outcome?.Value is null)
        {
            var reason = accountCall.Refusal?.Message ?? accountCall.Outcome?.Detail.Code ?? "unknown_error";
            issues.Add($"Unable to read platform account diagnostics: {reason}");
            return AZOAResult<CommerceConnectReadinessResponse>.Success(new CommerceConnectReadinessResponse(
                env,
                true,
                ctx.StripeAccountId,
                null,
                false,
                false,
                false,
                null,
                null,
                accountWebhookConfigured,
                connectWebhookConfigured,
                0,
                0,
                issues));
        }

        var acct = accountCall.Outcome.Value;
        acct.Capabilities.TryGetValue("card_payments", out var cardPayments);
        acct.Capabilities.TryGetValue("transfers", out var transfers);

        if (!string.Equals(transfers, "active", StringComparison.Ordinal))
            issues.Add($"Platform 'transfers' capability is '{transfers ?? "missing"}' (must be 'active' to fund connected accounts).");
        if (!acct.PayoutsEnabled)
            issues.Add("Platform 'payouts_enabled' is false.");
        if (!acct.ChargesEnabled)
            issues.Add("Platform 'charges_enabled' is false.");
        if (!acct.DetailsSubmitted)
            issues.Add("Platform 'details_submitted' is false; complete onboarding requirements in dashboard.");
        if (!string.IsNullOrWhiteSpace(acct.DisabledReason))
            issues.Add($"Platform account has disabled_reason '{acct.DisabledReason}'.");

        long availableUsdMinor = 0;
        long pendingUsdMinor = 0;
        var balanceCall = await stripeClient.GetBalanceAsync(ctx, ct);
        if (balanceCall.Succeeded && balanceCall.Outcome?.Value is not null)
        {
            availableUsdMinor = balanceCall.Outcome.Value.Available
                .Where(e => string.Equals(e.Currency, "usd", StringComparison.OrdinalIgnoreCase))
                .Sum(e => e.AmountMinor);
            pendingUsdMinor = balanceCall.Outcome.Value.Pending
                .Where(e => string.Equals(e.Currency, "usd", StringComparison.OrdinalIgnoreCase))
                .Sum(e => e.AmountMinor);
        }
        else
        {
            var reason = balanceCall.Refusal?.Message ?? balanceCall.Outcome?.Detail.Code ?? "unknown_error";
            issues.Add($"Unable to read platform balance: {reason}");
        }

        return AZOAResult<CommerceConnectReadinessResponse>.Success(new CommerceConnectReadinessResponse(
            env,
            true,
            acct.Id,
            acct.Country,
            acct.ChargesEnabled,
            acct.PayoutsEnabled,
            acct.DetailsSubmitted,
            cardPayments,
            transfers,
            accountWebhookConfigured,
            connectWebhookConfigured,
            availableUsdMinor,
            pendingUsdMinor,
            issues));
    }
}
