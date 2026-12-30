// SPDX-License-Identifier: UNLICENSED

using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Payouts;
using AZOA.WebAPI.Services.Commerce.Registration;
using FluentAssertions;

namespace AZOA.WebAPI.Tests.Commerce.Money;

public sealed class CommerceProjectTrackingTests
{
    [Fact]
    public async Task ListProjects_tracks_multiple_partners_independently_with_balances_payees_orders_payouts_and_foreign_counts()
    {
        var fx = new TestCommerceFixture(platformUsd: 250_000, ceilingMinor: 5_000);

        var aevani = await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest(
                "aevani", "test",
                PlatformId: "plat-aevani",
                EnabledRails: ["fiat_commerce", "unit_rail"],
                StatementDescriptorSuffix: "AEVANI"),
            "op:root");
        var ardanova = await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest(
                "ardanova", "test",
                PlatformId: "plat-ardanova",
                EnabledRails: ["fiat_commerce"],
                StatementDescriptorSuffix: "ARDANOVA"),
            "op:root");

        aevani.IsError.Should().BeFalse();
        ardanova.IsError.Should().BeFalse();

        var sellerConn = await fx.CreateOnboardedConnectedAccountAsync("aevani-seller");
        var sellerActive = fx.AddPayee("aevani", "test", aevani.Result!.BindingId, "sub-1", "seller", "active", sellerConn);
        fx.AddPayee("aevani", "test", aevani.Result.BindingId, "sub-2", "seller", "invited");
        fx.AddPayee("aevani", "test", aevani.Result.BindingId, "sub-3", "affiliate", "active");
        fx.AddPayee("aevani", "test", aevani.Result.BindingId, "sub-4", "affiliate", "invited");

        fx.AddPayee("ardanova", "test", ardanova.Result!.BindingId, "sub-5", "seller", "invited");

        var order = await fx.CreateAndPayOrderAsync("aevani", "aevani-ord-1", 10_000, sellerActive.Id);
        await fx.Releases.ReleaseOrderEarningsAsync("aevani", order.OrderId);
        await fx.Payouts.RunPayoutsAsync("aevani", new RunCommercePayoutRequest("test"));

        fx.Store.ForeignObjects.Add(new StripeForeignObject
        {
            Id = "fo-1",
            Environment = "test",
            StripeAccountId = fx.PlatformAccount,
            ObjectType = "payment_intent",
            StripeId = "pi_foreign_1",
            FirstSeen = DateTimeOffset.UtcNow,
            Count = 3,
        });

        var list = await fx.ProjectTracking.ListProjectsAsync();
        list.IsError.Should().BeFalse();
        list.Result.Should().HaveCount(2);

        var aevaniView = list.Result!.Single(p => p.SubProductId == "aevani");
        aevaniView.PlatformId.Should().Be("plat-aevani");
        aevaniView.EnabledRails.Should().BeEquivalentTo(["fiat_commerce", "unit_rail"]);
        aevaniView.State.Should().Be("test");
        aevaniView.Circuit.Should().Be("closed");
        aevaniView.Bindings.Should().ContainSingle(b => b.Mode == "broker" && b.State == "active" && !b.Compromised);
        aevaniView.Funds.Should().ContainSingle(f => f.ClearedMinor == 800 && f.AvailableToSendMinor == 800);
        aevaniView.Payees.SellerActiveCount.Should().Be(1);
        aevaniView.Payees.SellerInvitedCount.Should().Be(1);
        aevaniView.Payees.AffiliateActiveCount.Should().Be(1);
        aevaniView.Payees.AffiliateInvitedCount.Should().Be(1);
        aevaniView.OrderCount.Should().Be(1);
        aevaniView.PayoutCount.Should().Be(1);
        aevaniView.QuarantinedForeignCount.Should().Be(3);

        var ardanovaView = list.Result!.Single(p => p.SubProductId == "ardanova");
        ardanovaView.PlatformId.Should().Be("plat-ardanova");
        ardanovaView.EnabledRails.Should().BeEquivalentTo(["fiat_commerce"]);
        ardanovaView.Payees.SellerActiveCount.Should().Be(0);
        ardanovaView.Payees.SellerInvitedCount.Should().Be(1);
        ardanovaView.OrderCount.Should().Be(0);
        ardanovaView.PayoutCount.Should().Be(0);
        ardanovaView.Funds.Should().ContainSingle(f => f.ClearedMinor == 0);
    }

    [Fact]
    public async Task CheckConnectReadiness_reports_healthy_platform_without_exposing_secrets()
    {
        var fx = new TestCommerceFixture(platformUsd: 42_500, ceilingMinor: 0);
        var result = await fx.ProjectTracking.CheckConnectReadinessAsync("test");

        result.IsError.Should().BeFalse();
        var r = result.Result!;
        r.Configured.Should().BeTrue();
        r.AccountId.Should().Be(fx.PlatformAccount);
        r.ChargesEnabled.Should().BeTrue();
        r.PayoutsEnabled.Should().BeTrue();
        r.DetailsSubmitted.Should().BeTrue();
        r.CardPaymentsCapability.Should().Be("active");
        r.TransfersCapability.Should().Be("active");
        r.AccountWebhookConfigured.Should().BeTrue();
        r.ConnectWebhookConfigured.Should().BeTrue();
        r.AvailableUsdMinor.Should().Be(42_500);
        r.Issues.Should().BeEmpty();
    }

    [Fact]
    public async Task CheckConnectReadiness_surfaces_actionable_issues_when_transfers_inactive_or_webhooks_missing()
    {
        var diagnostics = new CommercePlatformAccountDiagnostics(
            Id: "acct_not_ready",
            Country: "US",
            ChargesEnabled: false,
            PayoutsEnabled: false,
            DetailsSubmitted: false,
            Capabilities: new Dictionary<string, string> { ["card_payments"] = "pending", ["transfers"] = "inactive" },
            ControllerType: "application",
            DisabledReason: "requirements.past_due",
            CurrentlyDue: ["external_account"],
            Livemode: false);

        var fx = new TestCommerceFixture(
            platformUsd: 0,
            ceilingMinor: 0,
            platformAccount: "acct_not_ready",
            customStripeClient: new DiagnosticsOverrideClient(diagnostics));
        fx.AccountWebhookSecrets = [];
        fx.ConnectWebhookSecrets = [];

        var result = await fx.ProjectTracking.CheckConnectReadinessAsync("test");

        result.IsError.Should().BeFalse();
        var r = result.Result!;
        r.Configured.Should().BeTrue();
        r.TransfersCapability.Should().Be("inactive");
        r.PayoutsEnabled.Should().BeFalse();
        r.AccountWebhookConfigured.Should().BeFalse();
        r.ConnectWebhookConfigured.Should().BeFalse();
        r.Issues.Should().Contain(i => i.Contains("transfers", StringComparison.OrdinalIgnoreCase));
        r.Issues.Should().Contain(i => i.Contains("payouts_enabled", StringComparison.OrdinalIgnoreCase));
        r.Issues.Should().Contain(i => i.Contains("account webhook", StringComparison.OrdinalIgnoreCase));
        r.Issues.Should().Contain(i => i.Contains("connect webhook", StringComparison.OrdinalIgnoreCase));
        r.Issues.Should().Contain(i => i.Contains("requirements.past_due", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RegisterBrokerSubProduct_refuses_frozen_or_offboarded_preserves_live_and_stores_webhook_and_origins()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);

        var live = await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest(
                "partner-live",
                "test",
                WebhookUrl: "https://partner.example.com/hook",
                AllowedReturnOrigins: ["https://partner.example.com/checkout"]),
            "op:root");
        live.IsError.Should().BeFalse();
        live.Result!.WebhookUrl.Should().Be("https://partner.example.com/hook");
        live.Result.AllowedReturnOrigins.Should().ContainSingle("https://partner.example.com");

        // Promote to live then re-register test: must NOT downgrade state from live back to test.
        var sp = await fx.Store.GetSubProductAsync("partner-live");
        sp!.State = "live";
        sp.Version++;
        var reReg = await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest("partner-live", "test"), "op:root");
        reReg.IsError.Should().BeFalse();
        reReg.Result!.State.Should().Be("live");
        reReg.Result.WebhookUrl.Should().Be("https://partner.example.com/hook");

        // Frozen/offboarding/offboarded refused
        foreach (var blockedState in new[] { "frozen", "offboarding", "offboarded" })
        {
            sp = await fx.Store.GetSubProductAsync("partner-live");
            sp!.State = blockedState;
            var refused = await fx.SubProducts.RegisterBrokerSubProductAsync(
                new RegisterBrokerSubProductRequest("partner-live", "test"), "op:root");
            refused.IsError.Should().BeTrue();
        }
    }

    private sealed class DiagnosticsOverrideClient(CommercePlatformAccountDiagnostics diagnostics) : ICommerceStripeClient
    {
        public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetPlatformAccountAsync(CommerceStripeContext context, CancellationToken ct = default)
            => Task.FromResult(CommerceCallResult<CommercePlatformAccountDiagnostics>.FromOutcome(
                StripeCommerceOutcome<CommercePlatformAccountDiagnostics>.Success(diagnostics, 200, diagnostics.Id)));

        public Task<CommerceCallResult<CommerceStripeBalance>> GetBalanceAsync(CommerceStripeContext context, CancellationToken ct = default)
            => Task.FromResult(CommerceCallResult<CommerceStripeBalance>.FromOutcome(
                StripeCommerceOutcome<CommerceStripeBalance>.Success(new CommerceStripeBalance([], [], false), 200, diagnostics.Id)));

        public Task<CommerceCallResult<AZOA.WebAPI.Providers.Stripe.StripeConnectedAccount>> CreateConnectedAccountAsync(CommerceStripeContext context, CommerceAccountRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<AZOA.WebAPI.Providers.Stripe.StripeConnectedAccount>> GetConnectedAccountAsync(CommerceStripeContext context, string accountId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetConnectedAccountDiagnosticsAsync(CommerceStripeContext context, string accountId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<AZOA.WebAPI.Providers.Stripe.StripeAccountLink>> CreateAccountLinkAsync(CommerceStripeContext context, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceCheckoutSessionResult>> CreateCheckoutSessionAsync(CommerceStripeContext context, CommerceCheckoutSessionRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceCheckoutSessionResult>> GetCheckoutSessionAsync(CommerceStripeContext context, string sessionId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommercePaymentIntentResult>> GetPaymentIntentAsync(CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<AZOA.WebAPI.Providers.Stripe.StripeTransfer>> CreateTransferAsync(CommerceStripeContext context, CommerceTransferRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<AZOA.WebAPI.Providers.Stripe.StripeTransfer>> GetTransferAsync(CommerceStripeContext context, string transferId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<AZOA.WebAPI.Providers.Stripe.StripeTransferList>> ListTransfersByGroupAsync(CommerceStripeContext context, string transferGroup, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<AZOA.WebAPI.Providers.Stripe.StripeTransferReversal>> ReverseTransferAsync(CommerceStripeContext context, CommerceReversalRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceRefundResult>> CreateRefundAsync(CommerceStripeContext context, CommerceRefundRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceRefundList>> ListRefundsByPaymentIntentAsync(CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceCustomerResult>> CreateCustomerAsync(CommerceStripeContext context, CommerceCustomerRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceSubscriptionCheckoutSessionResult>> CreateSubscriptionCheckoutSessionAsync(CommerceStripeContext context, CommerceSubscriptionCheckoutSessionRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceSubscriptionResult>> GetSubscriptionAsync(CommerceStripeContext context, string subscriptionId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceSubscriptionResult>> CancelSubscriptionAsync(CommerceStripeContext context, CommerceCancelSubscriptionRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommercePriceResult>> CreateRecurringPriceAsync(CommerceStripeContext context, CommerceCreateRecurringPriceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceSubscriptionResult>> UpdateSubscriptionPriceAsync(CommerceStripeContext context, CommerceUpdateSubscriptionPriceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceBillingPortalSessionResult>> CreateBillingPortalSessionAsync(CommerceStripeContext context, CommerceBillingPortalSessionRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CreateHoldPaymentIntentAsync(CommerceStripeContext context, CommerceCreateHoldPaymentIntentRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CapturePaymentIntentAsync(CommerceStripeContext context, CommerceCapturePaymentIntentRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CancelPaymentIntentAsync(CommerceStripeContext context, CommerceCancelPaymentIntentRequest request, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
