// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;

namespace AZOA.WebAPI.Services.Commerce.Payees;

/// <summary>Evaluates commerce payee payout eligibility and Aevani account readiness rules (spec §3.4).</summary>
public sealed class CommercePayeeReadiness(
    ICommercePayeeStore store,
    ICommerceCredentialResolver resolver,
    ICommerceStripeClient stripeClient) : ICommercePayeeEligibilityReader
{
    public const string CapabilityInactive = "inactive";
    public const string CapabilityActive = "active";
    public const string CapabilityRestricted = "restricted";

    /// <summary>
    /// Pure Aevani readiness evaluation (rule <c>394b8db1</c>, spec §3.4): US country, no <c>disabled_reason</c>,
    /// empty <c>currently_due</c>, active <c>transfers</c> capability, and <c>payouts_enabled</c>.
    /// </summary>
    public static (bool Ready, string CapabilityStatus, string Reason) EvaluateAccount(CommercePlatformAccountDiagnostics account)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (!string.Equals(account.Country, "US", StringComparison.OrdinalIgnoreCase))
            return (false, CapabilityRestricted, "unsupported_country");

        if (!string.IsNullOrWhiteSpace(account.DisabledReason))
            return (false, CapabilityRestricted, "account_disabled");

        if (account.CurrentlyDue is { Count: > 0 })
            return (false, CapabilityRestricted, "requirements_due");

        if (!account.TransfersActive)
            return (false, CapabilityInactive, "transfers_not_active");

        if (!account.PayoutsEnabled)
            return (false, CapabilityInactive, "payouts_not_enabled");

        return (true, CapabilityActive, "ready");
    }

    public async Task<CommercePayeeEligibility> IsEligibleForPayoutAsync(string payeeId, CancellationToken ct)
    {
        var payee = await store.GetPayeeAsync(payeeId, ct);
        if (payee is null)
            return new CommercePayeeEligibility(false, "missing", "payee_not_found", false);

        if (!string.Equals(payee.Status, "active", StringComparison.Ordinal))
            return new CommercePayeeEligibility(false, payee.Status, $"payee_{payee.Status}", false);

        if (string.IsNullOrWhiteSpace(payee.ConnectedAccountId))
            return new CommercePayeeEligibility(false, payee.Status, "connected_account_missing", false);

        var account = await store.GetConnectedAccountAsync(payee.ConnectedAccountId, ct);
        if (account is null)
            return new CommercePayeeEligibility(false, payee.Status, "connected_account_missing", false);

        if (account.Hold)
            return new CommercePayeeEligibility(false, payee.Status, "connected_account_held", false);

        if (!string.Equals(account.CapabilityStatus, CapabilityActive, StringComparison.Ordinal))
            return new CommercePayeeEligibility(false, payee.Status, $"capability_{account.CapabilityStatus}", false);

        return new CommercePayeeEligibility(true, payee.Status, "ready", true);
    }

    public async Task<CommercePayeeEligibility> EvaluateReadinessAsync(string payeeId, bool refreshFromStripe, CancellationToken ct)
    {
        if (!refreshFromStripe)
            return await IsEligibleForPayoutAsync(payeeId, ct);

        var payee = await store.GetPayeeAsync(payeeId, ct);
        if (payee is null)
            return new CommercePayeeEligibility(false, "missing", "payee_not_found", false);

        if (string.IsNullOrWhiteSpace(payee.ConnectedAccountId))
        {
            var missingReason = string.Equals(payee.Status, "active", StringComparison.Ordinal)
                ? "connected_account_missing"
                : $"payee_{payee.Status}";
            return new CommercePayeeEligibility(false, payee.Status, missingReason, false);
        }

        var account = await store.GetConnectedAccountAsync(payee.ConnectedAccountId, ct);
        if (account is null)
            return new CommercePayeeEligibility(false, payee.Status, "connected_account_missing", false);

        var resolution = await resolver.ResolveForRowAsync(
            new CommerceBindingRow(payee.BindingId, payee.SubProductId, payee.Environment), ct);
        if (!resolution.Resolved)
            return new CommercePayeeEligibility(false, payee.Status, $"credential_refused:{resolution.Refusal!.Code}", false);

        var diagnosticsCall = await stripeClient.GetConnectedAccountDiagnosticsAsync(
            resolution.Context!, account.StripeAccountId, ct);
        if (!diagnosticsCall.Succeeded || diagnosticsCall.Outcome?.Value is null)
        {
            var errorReason = diagnosticsCall.Refusal is not null
                ? $"stripe_refused:{diagnosticsCall.Refusal.Code}"
                : "stripe_unavailable";
            return new CommercePayeeEligibility(false, payee.Status, errorReason, false);
        }

        var (ready, capabilityStatus, reason) = EvaluateAccount(diagnosticsCall.Outcome.Value);
        if (!string.Equals(account.CapabilityStatus, capabilityStatus, StringComparison.Ordinal))
            await store.UpdateConnectedAccountCapabilityStatusAsync(account.Id, capabilityStatus, ct);

        if (!string.Equals(payee.Status, "active", StringComparison.Ordinal))
            return new CommercePayeeEligibility(false, payee.Status, $"payee_{payee.Status}", false);

        if (account.Hold)
            return new CommercePayeeEligibility(false, payee.Status, "connected_account_held", false);

        return new CommercePayeeEligibility(ready, payee.Status, reason, ready);
    }
}
