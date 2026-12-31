// SPDX-License-Identifier: UNLICENSED

using System.Buffers.Binary;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Webhooks;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Funds;
using AZOA.WebAPI.Services.Commerce.Ledger;
using AZOA.WebAPI.Services.Commerce.Notifications;
using AZOA.WebAPI.Services.Commerce.Orders;
using AZOA.WebAPI.Services.Commerce.Payees;
using AZOA.WebAPI.Services.Commerce.Payouts;
using AZOA.WebAPI.Services.Commerce.Refunds;
using AZOA.WebAPI.Services.Commerce.Registration;
using AZOA.WebAPI.Tests.Fiat.FakeStripe;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Tests.Commerce.Money;

public sealed class CommerceMoneyFlowTests
{
    [Fact]
    public async Task Full_happy_path_and_post_payout_shortfall_holds_only_causing_sub_product_payee()
    {
        var fx = new TestCommerceFixture(platformUsd: 100_000, ceilingMinor: 10_000);
        fx.Stripe.EnforceBalance = true;
        fx.Stripe.EnforceConnectedBalance = true;

        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest("store-alpha", "test", PlatformId: "plat-alpha", StatementDescriptorSuffix: "ALPHA", SellerFeeBps: 800),
            "op:test");
        reg.IsError.Should().BeFalse();

        var regOther = await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest("store-beta", "test", PlatformId: "plat-beta", StatementDescriptorSuffix: "BETA", SellerFeeBps: 800),
            "op:test");
        regOther.IsError.Should().BeFalse();

        var connectedId = await fx.CreateOnboardedConnectedAccountAsync("seller-shared");
        var alphaPayee = fx.AddActivePayee("store-alpha", "test", reg.Result!.BindingId, "seller-shared", "seller", connectedId);
        var betaPayee = fx.AddActivePayee("store-beta", "test", regOther.Result!.BindingId, "seller-shared", "seller", connectedId);

        // 1. Order + Checkout Session (claim written before call)
        var orderRes = await fx.Orders.CreateOrderAsync("store-alpha", new CreateCommerceOrderRequest(
            Environment: "test",
            RequestKey: "ord-req-1",
            Lines: [new CreateCommerceOrderLineRequest("sku-1", "Widget", 10_000, 1, PayeeId: alphaPayee.Id, ItemClass: "goods")],
            SuccessUrl: "https://example.test/ok",
            CancelUrl: "https://example.test/cancel",
            BuyerUserId: "buyer-1"));
        orderRes.IsError.Should().BeFalse();
        orderRes.Result!.CheckoutSessionId.Should().NotBeNullOrWhiteSpace();
        orderRes.Result.Status.Should().Be("created");

        var claim = await fx.Store.GetClaimByOrderAsync(orderRes.Result.OrderId);
        claim.Should().NotBeNull();
        claim!.StripeCheckoutSessionId.Should().Be(orderRes.Result.CheckoutSessionId);

        // 2. Complete checkout & dispatch webhook checkout.session.completed
        fx.Stripe.CompleteCheckoutSession(orderRes.Result.CheckoutSessionId!, paid: true);
        var fetchedSession = await fx.Gateway.GetCheckoutSessionAsync(fx.HarnessCredentials, orderRes.Result.CheckoutSessionId!);
        var webhookEvt = new VerifiedCommerceWebhookEvent(
            EventId: "evt_1",
            EventType: CommerceOrderWebhookSink.EventType,
            Environment: "test",
            StripeAccountId: fx.PlatformAccount,
            Livemode: false,
            PaymentIntentId: fetchedSession.Value!.PaymentIntentId,
            CheckoutSessionId: orderRes.Result.CheckoutSessionId,
            ConnectedAccountId: null,
            ChargeId: "ch_1",
            RefundId: null,
            TransferId: null,
            ObjectId: orderRes.Result.CheckoutSessionId,
            Hints: new Dictionary<string, string>(),
            CheckoutSession: fetchedSession.Value,
            PaymentIntent: null,
            AccountDiagnostics: null,
            ReceivedAt: DateTimeOffset.UtcNow);

        var sinkRes = await fx.WebhookSink.HandleAsync(webhookEvt, CancellationToken.None);
        sinkRes.Handled.Should().BeTrue();

        // Duplicate webhook is idempotent
        var dupRes = await fx.WebhookSink.HandleAsync(webhookEvt, CancellationToken.None);
        dupRes.Handled.Should().BeTrue();
        (await fx.Store.ListEarningsByOrderAsync(orderRes.Result.OrderId)).Should().ContainSingle();

        var earningsAfterPaid = await fx.Store.ListEarningsByOrderAsync(orderRes.Result.OrderId);
        earningsAfterPaid[0].Status.Should().Be("held");
        earningsAfterPaid[0].AmountMinor.Should().Be(9_200); // 10,000 - 8% (800 bps)

        var subBalBeforePayout = await fx.Balances.ReadTenantSubBalanceAsync("store-alpha", "test", reg.Result.BindingId);
        subBalBeforePayout.ClearedMinor.Should().Be(10_000);
        subBalBeforePayout.AvailableToSendMinor.Should().Be(10_000);

        // 3. Release succeeds (no open refund)
        var relRes = await fx.Releases.ReleaseOrderEarningsAsync("store-alpha", orderRes.Result.OrderId);
        relRes.IsError.Should().BeFalse();
        relRes.Result!.ReleasedCount.Should().Be(1);
        relRes.Result.ReleasedMinor.Should().Be(9_200);

        // 4. Payout run succeeds and posts transfer_out
        var payRes = await fx.Payouts.RunPayoutsAsync("store-alpha", new RunCommercePayoutRequest("test"));
        payRes.IsError.Should().BeFalse();
        payRes.Result!.PaidCount.Should().Be(1);
        payRes.Result.TotalPaidMinor.Should().Be(9_200);
        payRes.Result.Instructions[0].StripeTransferId.Should().NotBeNullOrWhiteSpace();

        var subBalAfterPayout = await fx.Balances.ReadTenantSubBalanceAsync("store-alpha", "test", reg.Result.BindingId);
        subBalAfterPayout.ClearedMinor.Should().Be(800);

        // Simulate payee withdrawing their connected balance so reversal fails with ConnectedBalanceInsufficient
        fx.Stripe.SetConnectedBalance(connectedId, "usd", 0);

        // 5. Full refund after payout -> reversal_shortfall posted & ONLY causing sub-product payee held
        var refRes = await fx.Refunds.RefundOrderAsync("store-alpha", orderRes.Result.OrderId, new CreateCommerceRefundRequest("ref-1"));
        refRes.IsError.Should().BeFalse();
        refRes.Result!.Status.Should().Be("succeeded");
        refRes.Result.ReversalShortfalls.Should().Be(1);

        var fundsEvents = await fx.Store.ListTenantFundsEventsAsync("store-alpha", "test", reg.Result.BindingId);
        fundsEvents.Should().Contain(e => e.Kind == "refund" && e.AmountMinor == -10_000);
        fundsEvents.Should().Contain(e => e.Kind == "reversal_shortfall" && e.AmountMinor == -9_200);

        var ledgerEvents = await fx.Store.ListLedgerEventsByScopeAsync("store-alpha", "test");
        ledgerEvents.Should().Contain(e => e.Kind == "reversal_shortfall");

        var alphaPayeeAfter = await fx.Store.GetPayeeAsync(alphaPayee.Id);
        var betaPayeeAfter = await fx.Store.GetPayeeAsync(betaPayee.Id);
        alphaPayeeAfter!.Status.Should().Be("held");
        betaPayeeAfter!.Status.Should().Be("active");

        // HIGH-2: reversal_shortfall must NOT be double-subtracted from cleared balance.
        var subBalAfterShortfall = await fx.Balances.ReadTenantSubBalanceAsync("store-alpha", "test", reg.Result.BindingId);
        subBalAfterShortfall.ClearedMinor.Should().Be(-9_200);
        subBalAfterShortfall.ReversalShortfallMinor.Should().Be(9_200);
    }

    [Fact]
    public async Task Release_is_blocked_when_an_open_refund_exists()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 1_000);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-block", "test"), "op:test");
        var connectedId = await fx.CreateOnboardedConnectedAccountAsync("seller-b");
        var payee = fx.AddActivePayee("store-block", "test", reg.Result!.BindingId, "seller-b", "seller", connectedId);

        var orderRes = await fx.CreateAndPayOrderAsync("store-block", "ord-block", 5_000, payee.Id);

        // Park a refund in awaiting_credentials (open refund status)
        fx.TailRefundRefusal = new CommerceCredentialRefusal(CommerceCredentialRefusalCode.KeyNotConfigured, "Temporarily offline.");
        var refundRes = await fx.Refunds.RefundOrderAsync("store-block", orderRes.OrderId, new CreateCommerceRefundRequest("ref-open"));
        refundRes.IsError.Should().BeFalse();
        refundRes.Result!.Status.Should().Be("awaiting_credentials");
        refundRes.Result.AwaitsCredentials.Should().BeTrue();

        var relRes = await fx.Releases.ReleaseOrderEarningsAsync("store-block", orderRes.OrderId);
        relRes.IsError.Should().BeTrue();
        relRes.Code.Should().Be(CommerceReleaseService.OpenRefundBlocksReleaseCode);

        (await fx.Store.ListEarningsByOrderAsync(orderRes.OrderId))[0].Status.Should().Be("held");
    }

    [Fact]
    public async Task Ambiguous_transfer_stays_sending_and_find_first_settles_exactly_once()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-amb", "test"), "op:test");
        var connectedId = await fx.CreateOnboardedConnectedAccountAsync("seller-c");
        var payee = fx.AddActivePayee("store-amb", "test", reg.Result!.BindingId, "seller-c", "seller", connectedId);

        var orderRes = await fx.CreateAndPayOrderAsync("store-amb", "ord-amb", 10_000, payee.Id);
        var relRes = await fx.Releases.ReleaseOrderEarningsAsync("store-amb", orderRes.OrderId);
        relRes.IsError.Should().BeFalse();

        // Timeout AFTER Stripe applies the transfer
        fx.Stripe.InjectFault(HttpMethod.Post, "/v1/transfers", FakeStripeFault.TimeoutAfterApply, times: 1);

        var firstRun = await fx.Payouts.RunPayoutsAsync("store-amb", new RunCommercePayoutRequest("test"));
        firstRun.IsError.Should().BeFalse();
        firstRun.Result!.SendingCount.Should().Be(1);
        firstRun.Result.PaidCount.Should().Be(0);
        firstRun.Result.FailedCount.Should().Be(0);
        firstRun.Result.Instructions[0].Status.Should().Be("sending");

        // No transfer_out posted while ambiguous
        var midEvents = await fx.Store.ListTenantFundsEventsAsync("store-amb", "test", reg.Result.BindingId);
        midEvents.Should().NotContain(e => e.Kind == "transfer_out");

        // Second run must find-first via GET /v1/transfers and NOT send a second POST
        var secondRun = await fx.Payouts.RunPayoutsAsync("store-amb", new RunCommercePayoutRequest("test"));
        secondRun.IsError.Should().BeFalse();
        secondRun.Result!.PaidCount.Should().Be(1);
        secondRun.Result.SendingCount.Should().Be(0);
        secondRun.Result.Instructions[0].Status.Should().Be("paid");

        fx.Stripe.CallsTo(HttpMethod.Post, "/v1/transfers").Should().ContainSingle();
        fx.Stripe.CallsTo(HttpMethod.Get, "/v1/transfers").Should().NotBeEmpty();

        var finalEvents = await fx.Store.ListTenantFundsEventsAsync("store-amb", "test", reg.Result.BindingId);
        finalEvents.Count(e => e.Kind == "transfer_out").Should().Be(1);
    }

    [Fact]
    public async Task Unset_unit_liability_ceiling_refuses_payout_send()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: null);
        await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-ceil", "test"), "op:test");

        var payRes = await fx.Payouts.RunPayoutsAsync("store-ceil", new RunCommercePayoutRequest("test"));
        payRes.IsError.Should().BeTrue();
        payRes.Code.Should().Be(CommercePayoutService.UnitLiabilityCeilingUnsetCode);
    }

    [Fact]
    public async Task Non_goods_item_class_is_refused_with_counsel_approval_required()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-gc5", "test"), "op:test");

        var res = await fx.Orders.CreateOrderAsync("store-gc5", new CreateCommerceOrderRequest(
            Environment: "test",
            RequestKey: "ord-bad-class",
            Lines: [new CreateCommerceOrderLineRequest("tok-1", "Virtual Token", 5_000, 1, ItemClass: "digital_asset")],
            SuccessUrl: "https://example.test/ok",
            CancelUrl: "https://example.test/cancel"));

        res.IsError.Should().BeTrue();
        res.Code.Should().Be(CommerceOrderService.CounselApprovalRequiredCode);
        fx.Stripe.CheckoutSessionCount.Should().Be(0);
    }

    [Fact]
    public async Task Order_creation_is_idempotent_and_rejects_conflicting_payload_for_same_key()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-idem", "test"), "op:test");

        var req = new CreateCommerceOrderRequest(
            Environment: "test",
            RequestKey: "same-key",
            Lines: [new CreateCommerceOrderLineRequest("sku-1", "Print", 2_500, 1)],
            SuccessUrl: "https://example.test/ok",
            CancelUrl: "https://example.test/cancel");

        var first = await fx.Orders.CreateOrderAsync("store-idem", req);
        var replay = await fx.Orders.CreateOrderAsync("store-idem", req);
        var conflict = await fx.Orders.CreateOrderAsync("store-idem", req with
        {
            Lines = [new CreateCommerceOrderLineRequest("sku-1", "Print", 9_900, 1)],
        });

        first.IsError.Should().BeFalse();
        replay.IsError.Should().BeFalse();
        replay.Result!.OrderId.Should().Be(first.Result!.OrderId);
        conflict.IsError.Should().BeTrue();
        conflict.Code.Should().Be(AZOA.WebAPI.Models.Responses.AzoaErrorCodes.Conflict);
        fx.Stripe.CheckoutSessionCount.Should().Be(1);
    }

    [Fact]
    public async Task Pre_payout_refund_reverses_earnings_posts_refund_debit_and_blocks_release()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-preref", "test"), "op:test");
        var conn = await fx.CreateOnboardedConnectedAccountAsync("seller-pr");
        var payee = fx.AddActivePayee("store-preref", "test", reg.Result!.BindingId, "seller-pr", "seller", conn);

        var orderRes = await fx.CreateAndPayOrderAsync("store-preref", "ord-preref", 10_000, payee.Id);
        var earningsBefore = await fx.Store.ListEarningsByOrderAsync(orderRes.OrderId);
        earningsBefore.Should().ContainSingle(e => e.Status == "held" && e.AmountMinor == 9_200);

        var refundRes = await fx.Refunds.RefundOrderAsync("store-preref", orderRes.OrderId, new CreateCommerceRefundRequest("ref-pre"));
        refundRes.IsError.Should().BeFalse();
        refundRes.Result!.Status.Should().Be("succeeded");

        var earningsAfter = await fx.Store.ListEarningsByOrderAsync(orderRes.OrderId);
        earningsAfter.Should().ContainSingle(e => e.Status == "reversed");

        var canonicalRefundId = CommerceRecordIds.Canonical(CommerceRefund.SchemaNameConst, refundRes.Result.RefundId);
        var canonicalEarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earningsAfter[0].Id);
        var ledger = await fx.Store.ListLedgerEventsByScopeAsync("store-preref", "test");
        ledger.Should().Contain(e => e.Kind == "refund_debit"
            && e.AmountMinor == -9_200
            && e.IdempotencyKey == $"refund_debit:{canonicalRefundId}:{canonicalEarningId}");

        var relRes = await fx.Releases.ReleaseOrderEarningsAsync("store-preref", orderRes.OrderId);
        relRes.IsError.Should().BeTrue();
        relRes.Code.Should().Be(CommerceReleaseService.OrderRefundedOrCanceledCode);
    }

    [Fact]
    public async Task Refund_is_refused_with_payout_in_flight_when_earning_is_instructed()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-inf", "test"), "op:test");
        var conn = await fx.CreateOnboardedConnectedAccountAsync("seller-inf");
        var payee = fx.AddActivePayee("store-inf", "test", reg.Result!.BindingId, "seller-inf", "seller", conn);

        var orderRes = await fx.CreateAndPayOrderAsync("store-inf", "ord-inf", 10_000, payee.Id);
        await fx.Releases.ReleaseOrderEarningsAsync("store-inf", orderRes.OrderId);

        fx.Stripe.InjectFault(HttpMethod.Post, "/v1/transfers", FakeStripeFault.TimeoutAfterApply, times: 1);
        var payRes = await fx.Payouts.RunPayoutsAsync("store-inf", new RunCommercePayoutRequest("test"));
        payRes.Result!.SendingCount.Should().Be(1);

        var earningsMid = await fx.Store.ListEarningsByOrderAsync(orderRes.OrderId);
        earningsMid.Should().ContainSingle(e => e.Status == "instructed");

        var refRes = await fx.Refunds.RefundOrderAsync("store-inf", orderRes.OrderId, new CreateCommerceRefundRequest("ref-blocked"));
        refRes.IsError.Should().BeTrue();
        refRes.Code.Should().Be(CommerceRefundService.PayoutInFlightCode);
    }

    [Fact]
    public async Task Ambiguous_transfer_with_empty_list_replays_existing_instruction_and_truncated_list_stays_sending()
    {
        // Truncated list (HasMore=true) must leave sending & instructed without creating a second transfer.
        var spy = new FindFirstOverrideClient(listResult: new StripeTransferList([], HasMore: true));
        var fxTrunc = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0, customStripeClient: spy);
        spy.Inner = new CommerceStripeClient(fxTrunc.Gateway);
        var regT = await fxTrunc.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-trunc", "test"), "op:test");
        var payeeT = fxTrunc.AddActivePayee("store-trunc", "test", regT.Result!.BindingId, "s-t", "seller", "acct_conn_t");
        var ordT = await fxTrunc.CreateAndPayOrderAsync("store-trunc", "ord-t", 5_000, payeeT.Id);
        await fxTrunc.Releases.ReleaseOrderEarningsAsync("store-trunc", ordT.OrderId);

        spy.CreateTransferOutcome = StripeCommerceOutcome<StripeTransfer>.Unknown(StripeAmbiguity.Timeout, null, 504);
        var r1 = await fxTrunc.Payouts.RunPayoutsAsync("store-trunc", new RunCommercePayoutRequest("test"));
        r1.Result!.SendingCount.Should().Be(1);
        (await fxTrunc.Store.ListEarningsByOrderAsync(ordT.OrderId))[0].Status.Should().Be("instructed");

        var r2 = await fxTrunc.Payouts.RunPayoutsAsync("store-trunc", new RunCommercePayoutRequest("test"));
        r2.Result!.SendingCount.Should().Be(1);
        spy.CreateTransferCalls.Should().HaveCount(1);

        // Non-truncated empty list replays using the EXISTING instruction Id and CreationToken.
        spy.ListResult = new StripeTransferList([], HasMore: false);
        spy.CreateTransferOutcome = StripeCommerceOutcome<StripeTransfer>.Success(
            new StripeTransfer { TransferId = "tr_replay_1", Destination = "acct_conn_t", AmountMinorUnits = 4_600, Currency = "usd", IntentId = spy.CreateTransferCalls[0].IntentId }, 200, "req");
        var r3 = await fxTrunc.Payouts.RunPayoutsAsync("store-trunc", new RunCommercePayoutRequest("test"));
        r3.Result!.PaidCount.Should().Be(1);
        spy.CreateTransferCalls.Should().HaveCount(2);
        spy.CreateTransferCalls[1].IntentId.Should().Be(spy.CreateTransferCalls[0].IntentId);
        spy.CreateTransferCalls[1].IdempotencyKey.Should().Be(spy.CreateTransferCalls[0].IdempotencyKey);
        fxTrunc.Store.Instructions.Should().HaveCount(1);
    }

    [Fact]
    public async Task Webhook_strictly_verifies_session_status_payment_currency_and_amount()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-i9", "test"), "op:test");
        var payee = fx.AddActivePayee("store-i9", "test", reg.Result!.BindingId, "s-i9", "seller", "acct_i9");

        var orderRes = await fx.Orders.CreateOrderAsync("store-i9", new CreateCommerceOrderRequest(
            "test", "ord-i9", [new CreateCommerceOrderLineRequest("sku", "Item", 10_000, 1, PayeeId: payee.Id)],
            "https://example.test/ok", "https://example.test/cancel"));
        var sessId = orderRes.Result!.CheckoutSessionId!;

        VerifiedCommerceWebhookEvent MakeEvt(CommerceCheckoutSessionResult? session) => new(
            "evt_i9", CommerceOrderWebhookSink.EventType, "test", fx.PlatformAccount, false,
            "pi_i9", sessId, null, "ch_i9", null, null, sessId, new Dictionary<string, string>(),
            session, null, null, DateTimeOffset.UtcNow);

        // Missing CheckoutSession -> Retry
        (await fx.WebhookSink.HandleAsync(MakeEvt(null), CancellationToken.None)).Retryable.Should().BeTrue();

        // Unpaid -> Ignored
        var unpaid = new CommerceCheckoutSessionResult(sessId, null, "pi_i9", "complete", "unpaid", 10_000, "usd", null, false, null, new Dictionary<string, string>());
        (await fx.WebhookSink.HandleAsync(MakeEvt(unpaid), CancellationToken.None)).Handled.Should().BeFalse();

        // Amount mismatch -> Ignored, no payment or funds created
        var wrongAmt = new CommerceCheckoutSessionResult(sessId, null, "pi_i9", "complete", "paid", 5_000, "usd", null, false, null, new Dictionary<string, string>());
        (await fx.WebhookSink.HandleAsync(MakeEvt(wrongAmt), CancellationToken.None)).Handled.Should().BeFalse();

        // Missing AmountTotalMinor -> Ignored (no fallback to order.TotalMinor)
        var nullAmt = new CommerceCheckoutSessionResult(sessId, null, "pi_i9", "complete", "paid", null, "usd", null, false, null, new Dictionary<string, string>());
        (await fx.WebhookSink.HandleAsync(MakeEvt(nullAmt), CancellationToken.None)).Handled.Should().BeFalse();

        // Wrong currency -> Ignored
        var wrongCurr = new CommerceCheckoutSessionResult(sessId, null, "pi_i9", "complete", "paid", 10_000, "eur", null, false, null, new Dictionary<string, string>());
        (await fx.WebhookSink.HandleAsync(MakeEvt(wrongCurr), CancellationToken.None)).Handled.Should().BeFalse();

        fx.Store.Payments.Should().BeEmpty();
        fx.Store.FundsEvents.Should().BeEmpty();
        fx.Store.Allocations.Should().BeEmpty();
    }

    [Fact]
    public async Task Shipping_tax_largest_remainder_payee_subject_and_graceful_affiliate_omission_work()
    {
        var fx = new TestCommerceFixture(platformUsd: 100_000, ceilingMinor: 0);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest("store-ship", "test", SellerFeeBps: 1000, AllowedReturnOrigins: ["https://shop.example.com"]),
            "op:test");
        var bindingKey = CommerceRecordIds.KeyOf(CommerceCredentialBinding.SchemaNameConst, reg.Result!.BindingId);

        var s1Key = CommercePayeeId.DeterministicPayeeKey(bindingKey, "seller-one", "seller");
        var s2Key = CommercePayeeId.DeterministicPayeeKey(bindingKey, "seller-two", "seller");
        fx.Store.Payees[s1Key] = new CommercePayee { Id = s1Key, SubProductId = "store-ship", Environment = "test", BindingId = reg.Result.BindingId, Subject = "seller-one", Kind = "seller", Status = "active", ConnectedAccountId = "acct_s1" };
        fx.Store.Payees[s2Key] = new CommercePayee { Id = s2Key, SubProductId = "store-ship", Environment = "test", BindingId = reg.Result.BindingId, Subject = "seller-two", Kind = "seller", Status = "active", ConnectedAccountId = "acct_s2" };

        // Disallowed origin rejected
        var badOrigin = await fx.Orders.CreateOrderAsync("store-ship", new CreateCommerceOrderRequest(
            "test", "ord-badorig", [new CreateCommerceOrderLineRequest("sku", "A", 1_000, 1, PayeeSubject: "seller-one")],
            "https://evil.example.com/ok", "https://shop.example.com/cancel"));
        badOrigin.IsError.Should().BeTrue();

        // Overflow rejected
        var overflow = await fx.Orders.CreateOrderAsync("store-ship", new CreateCommerceOrderRequest(
            "test", "ord-ovf", [new CreateCommerceOrderLineRequest("sku", "A", long.MaxValue / 2, 3)],
            "https://shop.example.com/ok", "https://shop.example.com/cancel"));
        overflow.IsError.Should().BeTrue();

        // Two equal lines + 101 shipping (51 / 50 largest remainder tie-broken by lineNo) + 200 tax + unaccepted affiliate subject (gracefully omitted)
        var orderRes = await fx.Orders.CreateOrderAsync("store-ship", new CreateCommerceOrderRequest(
            Environment: "test",
            RequestKey: "ord-ship",
            Lines:
            [
                new CreateCommerceOrderLineRequest("sku-1", "Item 1", 1_000, 1, PayeeSubject: "seller-one"),
                new CreateCommerceOrderLineRequest("sku-2", "Item 2", 1_000, 1, PayeeSubject: "seller-two"),
            ],
            SuccessUrl: "https://shop.example.com/ok",
            CancelUrl: "https://shop.example.com/cancel",
            AffiliateCommissionMinor: 100,
            ShippingMinor: 101,
            TaxMinor: 200,
            AffiliatePayeeSubject: "not-yet-onboarded"));
        orderRes.IsError.Should().BeFalse();

        var order = await fx.Store.GetOrderAsync(orderRes.Result!.OrderId);
        order!.TotalMinor.Should().Be(2_301);

        fx.Stripe.CompleteCheckoutSession(orderRes.Result.CheckoutSessionId!, paid: true);
        var fetched = await fx.Gateway.GetCheckoutSessionAsync(fx.HarnessCredentials, orderRes.Result.CheckoutSessionId!);
        var evt = new VerifiedCommerceWebhookEvent(
            "evt_ship", CommerceOrderWebhookSink.EventType, "test", fx.PlatformAccount, false,
            fetched.Value!.PaymentIntentId, orderRes.Result.CheckoutSessionId, null, "ch_ship",
            null, null, orderRes.Result.CheckoutSessionId, new Dictionary<string, string>(),
            fetched.Value, null, null, DateTimeOffset.UtcNow);
        (await fx.WebhookSink.HandleAsync(evt, CancellationToken.None)).Handled.Should().BeTrue();

        var earnings = await fx.Store.ListEarningsByOrderAsync(orderRes.Result.OrderId);
        earnings.Should().HaveCount(2); // affiliate omitted
        var e1 = earnings.Single(e => e.PayeeId == CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, s1Key));
        var e2 = earnings.Single(e => e.PayeeId == CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, s2Key));
        // 1000 - 10% fee (100) = 900 + shipping share (51 to line 1, 50 to line 2)
        e1.AmountMinor.Should().Be(951);
        e2.AmountMinor.Should().Be(950);
    }

    [Fact]
    public async Task Partner_callback_dispatcher_signs_exact_length_prefixed_hmac_and_handles_failures_safely()
    {
        var store = new InMemoryCommerceMoneyStore();
        store.SubProducts["sp-cb"] = new SubProductState
        {
            Id = "sp-cb",
            SubProductId = "sp-cb",
            State = "test",
            Capabilities = JsonSerializer.SerializeToElement(new { webhookUrl = "https://partner.example.com/webhooks/azoa" }),
        };

        var guard = new WebhookSsrfGuard();
        guard.UseResolver(_ => [IPAddress.Parse("93.184.216.34")]);

        HttpRequestMessage? captured = null;
        string? capturedBody = null;
        var statusToReturn = HttpStatusCode.OK;
        var handler = new DelegateHttpMessageHandler(async req =>
        {
            captured = req;
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(statusToReturn);
        });
        var factory = new StubHttpClientFactory(() => new HttpClient(handler, disposeHandler: false));
        var opts = Options.Create(new CommerceMoneyOptions
        {
            PartnerWebhookSecrets = new(StringComparer.OrdinalIgnoreCase) { ["sp-cb"] = "whsec_partner_unit_secret" },
        });
        var dispatcher = new CommercePartnerCallbackDispatcher(
            store, opts, factory, guard, new WebhookHmacSigner(), NullLogger<CommercePartnerCallbackDispatcher>.Instance);

        await dispatcher.DispatchAsync(new CommercePartnerCallbackEvent(
            "sp-cb", "test", "commerce.order.paid", "commerce.order.paid:123", new { orderId = "commerce_order:123" }));

        captured.Should().NotBeNull();
        var ts = captured!.Headers.GetValues(CommercePartnerCallbackDispatcher.TimestampHeader).Single();
        var sig = captured.Headers.GetValues(CommercePartnerCallbackDispatcher.SignatureHeader).Single();
        var idem = captured.Headers.GetValues(CommercePartnerCallbackDispatcher.IdempotencyHeader).Single();
        idem.Should().Be("commerce.order.paid:123");

        // Verify exact preimage: be32(utf8Len(ts)) || utf8(ts) || utf8(rawBody)
        var tsBytes = Encoding.UTF8.GetBytes(ts);
        var bodyBytes = Encoding.UTF8.GetBytes(capturedBody!);
        var preimage = new byte[4 + tsBytes.Length + bodyBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(preimage.AsSpan(0, 4), (uint)tsBytes.Length);
        tsBytes.CopyTo(preimage.AsSpan(4));
        bodyBytes.CopyTo(preimage.AsSpan(4 + tsBytes.Length));
        var expectedSig = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("whsec_partner_unit_secret"), preimage)).ToLowerInvariant();
        sig.Should().Be(expectedSig);

        // Non-2xx response must NOT throw.
        statusToReturn = HttpStatusCode.InternalServerError;
        var act = () => dispatcher.DispatchAsync(new CommercePartnerCallbackEvent("sp-cb", "test", "commerce.order.paid", "id-2", new { }));
        await act.Should().NotThrowAsync();

        // Missing secret is a fail-closed no-op.
        captured = null;
        var noSecret = new CommercePartnerCallbackDispatcher(
            store, Options.Create(new CommerceMoneyOptions()), factory, guard, new WebhookHmacSigner(), NullLogger<CommercePartnerCallbackDispatcher>.Instance);
        await noSecret.DispatchAsync(new CommercePartnerCallbackEvent("sp-cb", "test", "commerce.order.paid", "id-3", new { }));
        captured.Should().BeNull();
    }

    [Fact]
    public async Task Multi_tenant_headroom_reserves_other_active_binding_cleared_balance()
    {
        // Order adds 10,000 to platformUsd (5,000 + 10,000 = 15,000 available).
        // Other tenant B has 6,000 cleared -> headroom = 15,000 - 2,000 - 6,000 = 7,000 < 9,200!
        var fx = new TestCommerceFixture(platformUsd: 5_000, ceilingMinor: 2_000);
        var regA = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-m1", "test"), "op:test");
        var regB = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-m2", "test"), "op:test");
        var connA = await fx.CreateOnboardedConnectedAccountAsync("seller-m1");
        var payeeA = fx.AddActivePayee("store-m1", "test", regA.Result!.BindingId, "seller-m1", "seller", connA);

        var ordA = await fx.CreateAndPayOrderAsync("store-m1", "ord-m1", 10_000, payeeA.Id);
        await fx.Releases.ReleaseOrderEarningsAsync("store-m1", ordA.OrderId);
        // Other tenant B has 6,000 cleared -> headroom = 15,000 - 2,000 - 6,000 = 7,000 < 9,200!
        await fx.Funds.AppendEventAsync("store-m2", "test", regB.Result!.BindingId, "charge_available", 6_000, "pi_other_b");

        var payRes = await fx.Payouts.RunPayoutsAsync("store-m1", new RunCommercePayoutRequest("test"));
        payRes.IsError.Should().BeTrue();
        payRes.Code.Should().Be(CommercePayoutService.InsufficientBalanceCode);
    }

    [Fact]
    public async Task Refund_enforces_full_refund_strict_find_first_and_exact_transfer_reversal()
    {
        var fx = new TestCommerceFixture(platformUsd: 100_000, ceilingMinor: 0);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-rf", "test"), "op:test");
        var conn = await fx.CreateOnboardedConnectedAccountAsync("seller-rf");
        var payee = fx.AddActivePayee("store-rf", "test", reg.Result!.BindingId, "seller-rf", "seller", conn);

        // Two paid orders/payouts for the SAME payee so there are two distinct transfers!
        var ord1 = await fx.CreateAndPayOrderAsync("store-rf", "ord-rf-1", 10_000, payee.Id);
        await fx.Releases.ReleaseOrderEarningsAsync("store-rf", ord1.OrderId);
        await fx.Payouts.RunPayoutsAsync("store-rf", new RunCommercePayoutRequest("test"));

        var ord2 = await fx.CreateAndPayOrderAsync("store-rf", "ord-rf-2", 8_000, payee.Id);
        await fx.Releases.ReleaseOrderEarningsAsync("store-rf", ord2.OrderId);
        await fx.Payouts.RunPayoutsAsync("store-rf", new RunCommercePayoutRequest("test"));

        // Partial refund rejected
        var partial = await fx.Refunds.RefundOrderAsync("store-rf", ord2.OrderId, new CreateCommerceRefundRequest("ref-part", 1_000));
        partial.IsError.Should().BeTrue();
        partial.Code.Should().Be(AzoaErrorCodes.InvalidRequest);

        // Refund ord2 -> must reverse ord2's exact transfer (7,360), not ord1's (9,200)!
        var ref2 = await fx.Refunds.RefundOrderAsync("store-rf", ord2.OrderId, new CreateCommerceRefundRequest("ref-2"));
        ref2.IsError.Should().BeFalse();
        ref2.Result!.ReversalsSucceeded.Should().Be(1);
        ref2.Result.ReversalsFailed.Should().Be(0);

        // Second refund with different RequestKey rejected
        var dup = await fx.Refunds.RefundOrderAsync("store-rf", ord2.OrderId, new CreateCommerceRefundRequest("ref-2-dup"));
        dup.IsError.Should().BeTrue();
        dup.Code.Should().Be(AzoaErrorCodes.Conflict);

        // Same RequestKey with mismatched amount rejected
        var mismatch = await fx.Refunds.RefundOrderAsync("store-rf", ord2.OrderId, new CreateCommerceRefundRequest("ref-2", 500));
        mismatch.IsError.Should().BeTrue();
        mismatch.Code.Should().Be(AzoaErrorCodes.Conflict);

        // Callback emitted for refund with exact contract payload (NEW-C1)
        var refundCallback = fx.DispatchedCallbacks.Should().ContainSingle(c => c.EventType == CommerceRefundService.OrderRefundedCallbackType).Subject;
        var cbData = JsonSerializer.SerializeToElement(refundCallback.Data);
        cbData.GetProperty("requestKey").GetString().Should().Be("ord-rf-2");
        cbData.GetProperty("orderRequestKey").GetString().Should().Be("ord-rf-2");
        cbData.GetProperty("refundRequestKey").GetString().Should().Be("ref-2");
        cbData.GetProperty("checkoutSessionId").GetString().Should().Be(ord2.CheckoutSessionId);
        cbData.GetProperty("orderId").GetString().Should().Be(CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, ord2.OrderId));
        cbData.GetProperty("refundId").GetString().Should().Be(ref2.Result.RefundId);
        cbData.GetProperty("amountMinor").GetInt64().Should().Be(8_000);
        cbData.GetProperty("currency").GetString().Should().Be("USD");
    }

    [Fact]
    public async Task Hash_chain_append_retries_on_sequence_conflict_and_webhook_converges_idempotently()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-hc", "test"), "op:test");

        fx.Store.FailNextFundsEventCreates = 2;
        var appended = await fx.Funds.AppendEventAsync("store-hc", "test", reg.Result!.BindingId, "charge_available", 1_000, "pi_hc_1");
        appended.Should().BeTrue();
        fx.Store.FundsEvents.Should().ContainSingle();

        // Exhausting retries throws
        fx.Store.FailNextFundsEventCreates = 20;
        var act = () => fx.Funds.AppendEventAsync("store-hc", "test", reg.Result.BindingId, "charge_available", 1_000, "pi_hc_2");
        await act.Should().ThrowAsync<InvalidOperationException>();
        fx.Store.FailNextFundsEventCreates = 0;

        // Webhook convergence when payment row already exists without earnings
        var payee = fx.AddActivePayee("store-hc", "test", reg.Result.BindingId, "s-hc", "seller", "acct_hc");
        var ord = await fx.Orders.CreateOrderAsync("store-hc", new CreateCommerceOrderRequest(
            "test", "ord-hc", [new CreateCommerceOrderLineRequest("sku", "G", 5_000, 1, PayeeId: payee.Id)],
            "https://example.test/ok", "https://example.test/cancel"));
        fx.Stripe.CompleteCheckoutSession(ord.Result!.CheckoutSessionId!, paid: true);
        var fetched = await fx.Gateway.GetCheckoutSessionAsync(fx.HarnessCredentials, ord.Result.CheckoutSessionId!);
        var canonicalOrd = CommerceRecordIds.Canonical(CommerceOrder.SchemaNameConst, ord.Result.OrderId);
        await fx.Store.TryCreatePaymentAsync(new CommercePayment
        {
            Id = CommerceHashChain.NewKey(),
            OrderId = canonicalOrd,
            SubProductId = "store-hc",
            Environment = "test",
            BindingId = reg.Result.BindingId,
            StripeAccountId = fx.PlatformAccount,
            StripePaymentIntentId = fetched.Value!.PaymentIntentId!,
            AmountMinor = 5_000,
            Currency = "USD",
            Status = "paid",
        });

        var evt = new VerifiedCommerceWebhookEvent(
            "evt_hc", CommerceOrderWebhookSink.EventType, "test", fx.PlatformAccount, false,
            fetched.Value.PaymentIntentId, ord.Result.CheckoutSessionId, null, "ch_hc",
            null, null, ord.Result.CheckoutSessionId, new Dictionary<string, string>(),
            fetched.Value, null, null, DateTimeOffset.UtcNow);
        (await fx.WebhookSink.HandleAsync(evt, CancellationToken.None)).Handled.Should().BeTrue();
        (await fx.Store.ListEarningsByOrderAsync(ord.Result.OrderId)).Should().ContainSingle(e => e.AmountMinor == 4_600);
        fx.DispatchedCallbacks.Should().Contain(c => c.EventType == CommerceOrderWebhookSink.OrderPaidCallbackType);
    }

    [Fact]
    public async Task Order_replay_resumes_claimed_session_and_refetches_created_checkout_url()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-rep", "test"), "op:test");

        var req = new CreateCommerceOrderRequest(
            "test", "ord-rep", [new CreateCommerceOrderLineRequest("sku", "Print", 2_000, 1)],
            "https://example.test/ok", "https://example.test/cancel");

        fx.Stripe.InjectFault(HttpMethod.Post, "/v1/checkout/sessions", FakeStripeFault.ServerErrorBeforeApply, times: 1);
        var first = await fx.Orders.CreateOrderAsync("store-rep", req);
        first.IsError.Should().BeTrue();
        first.Result!.Status.Should().Be("claimed");

        // Second call replays claimed session and succeeds
        var resumed = await fx.Orders.CreateOrderAsync("store-rep", req);
        resumed.IsError.Should().BeFalse();
        resumed.Result!.Status.Should().Be("created");
        resumed.Result.CheckoutUrl.Should().NotBeNullOrWhiteSpace();

        // Third call re-fetches created session and still returns CheckoutUrl
        var refetched = await fx.Orders.CreateOrderAsync("store-rep", req);
        refetched.IsError.Should().BeFalse();
        refetched.Result!.CheckoutSessionId.Should().Be(resumed.Result.CheckoutSessionId);
        refetched.Result.CheckoutUrl.Should().Be(resumed.Result.CheckoutUrl);
    }

    [Fact]
    public async Task Controller_authz_returns_404_for_foreign_offboarded_or_unscoped_child_and_503_when_frozen()
    {
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0);
        var ownerTenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();

        await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest("sp-auth", "test", IdentityTenantId: ownerTenantId.ToString("D")), "op:test");

        CommerceController MakeController(ClaimsPrincipal principal)
        {
            var ctrl = new CommerceController(fx.Store, fx.Orders, fx.Releases, fx.Payouts, fx.Refunds);
            ctrl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } };
            return ctrl;
        }

        ClaimsPrincipal ApiKeyPrincipal(Guid subject, string? scope, Guid? acting = null)
        {
            var claims = new List<Claim>
            {
                new("AuthMethod", "ApiKey"),
                new("UserId", subject.ToString("D")),
            };
            if (scope is not null) claims.Add(new("scope", scope));
            if (acting is not null) claims.Add(new("act_as_tenant", acting.Value.ToString("D")));
            return new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
        }

        // Unknown sub-product -> 404
        var unknown = await MakeController(ApiKeyPrincipal(ownerTenantId, AzoaScopes.TenantProvision)).GetOrder("missing", "o1", CancellationToken.None);
        unknown.Result.Should().BeOfType<NotFoundObjectResult>();

        // Foreign tenant -> 404
        var foreign = await MakeController(ApiKeyPrincipal(otherTenantId, AzoaScopes.TenantProvision)).GetOrder("sp-auth", "o1", CancellationToken.None);
        foreign.Result.Should().BeOfType<NotFoundObjectResult>();

        // Child credential without tenant:provision -> 404
        var childNoScope = await MakeController(ApiKeyPrincipal(otherTenantId, "other:scope", acting: ownerTenantId)).GetOrder("sp-auth", "o1", CancellationToken.None);
        childNoScope.Result.Should().BeOfType<NotFoundObjectResult>();

        // Frozen sub-product refuses mutations (503) while reads pass through to order lookup (404 order not found)
        var sp = await fx.Store.GetSubProductAsync("sp-auth");
        sp!.State = "frozen";
        var frozenMut = await MakeController(ApiKeyPrincipal(ownerTenantId, AzoaScopes.TenantProvision))
            .RunPayouts("sp-auth", new RunCommercePayoutRequest("test"), CancellationToken.None);
        frozenMut.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

        // Offboarded -> 404
        sp.State = "offboarded";
        var offboarded = await MakeController(ApiKeyPrincipal(ownerTenantId, AzoaScopes.TenantProvision)).GetOrder("sp-auth", "o1", CancellationToken.None);
        offboarded.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Mixed_house_and_seller_order_retains_house_shipping_share_and_rounds_fee_half_up()
    {
        var fx = new TestCommerceFixture(platformUsd: 100_000, ceilingMinor: 0);
        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(
            new RegisterBrokerSubProductRequest("store-m3", "test", SellerFeeBps: 500), "op:test");
        var seller = fx.AddActivePayee("store-m3", "test", reg.Result!.BindingId, "seller-m3", "seller", "acct_m3");

        // Mixed $50 house line + $50 seller line + $5 shipping -> seller receives $2.50 shipping (not $5.00).
        var mixedOrder = await fx.Orders.CreateOrderAsync("store-m3", new CreateCommerceOrderRequest(
            Environment: "test",
            RequestKey: "ord-m3-mixed",
            Lines:
            [
                new CreateCommerceOrderLineRequest("house-sku", "House Item", 5_000, 1, PayeeId: null),
                new CreateCommerceOrderLineRequest("seller-sku", "Seller Item", 5_000, 1, PayeeId: seller.Id),
            ],
            SuccessUrl: "https://example.test/ok",
            CancelUrl: "https://example.test/cancel",
            ShippingMinor: 500));
        mixedOrder.IsError.Should().BeFalse();

        fx.Stripe.CompleteCheckoutSession(mixedOrder.Result!.CheckoutSessionId!, paid: true);
        var fetchedMixed = await fx.Gateway.GetCheckoutSessionAsync(fx.HarnessCredentials, mixedOrder.Result.CheckoutSessionId!);
        var mixedEvt = new VerifiedCommerceWebhookEvent(
            "evt_m3_mixed", CommerceOrderWebhookSink.EventType, "test", fx.PlatformAccount, false,
            fetchedMixed.Value!.PaymentIntentId, mixedOrder.Result.CheckoutSessionId, null, "ch_m3_mixed",
            null, null, mixedOrder.Result.CheckoutSessionId, new Dictionary<string, string>(),
            fetchedMixed.Value, null, null, DateTimeOffset.UtcNow);
        (await fx.WebhookSink.HandleAsync(mixedEvt, CancellationToken.None)).Handled.Should().BeTrue();

        var mixedEarnings = await fx.Store.ListEarningsByOrderAsync(mixedOrder.Result.OrderId);
        mixedEarnings.Should().ContainSingle();
        // 5,000 - 5% (250) = 4,750 net + 250 house-aware shipping share = 5,000 (not 5,250).
        mixedEarnings[0].AmountMinor.Should().Be(5_000);

        // Half-up fee rounding: 1,010 * 500 bps / 10,000 = 50.5 -> fee 51, seller net 959 (not fee 50 / net 960).
        var roundOrder = await fx.CreateAndPayOrderAsync("store-m3", "ord-m3-round", 1_010, seller.Id);
        var roundEarnings = await fx.Store.ListEarningsByOrderAsync(roundOrder.OrderId);
        roundEarnings.Should().ContainSingle();
        roundEarnings[0].AmountMinor.Should().Be(959);
    }

    [Fact]
    public async Task Confirmed_unsent_replay_is_blocked_when_headroom_drops_below_ceiling()
    {
        var spy = new FindFirstOverrideClient(listResult: new StripeTransferList([], HasMore: false))
        {
            AvailableUsd = 100_000,
        };
        var fx = new TestCommerceFixture(platformUsd: 50_000, ceilingMinor: 0, customStripeClient: spy);
        spy.Inner = new CommerceStripeClient(fx.Gateway);

        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-h1", "test"), "op:test");
        var payee = fx.AddActivePayee("store-h1", "test", reg.Result!.BindingId, "s-h1", "seller", "acct_conn_h1");
        var ord = await fx.CreateAndPayOrderAsync("store-h1", "ord-h1", 5_000, payee.Id);
        await fx.Releases.ReleaseOrderEarningsAsync("store-h1", ord.OrderId);

        spy.CreateTransferOutcome = StripeCommerceOutcome<StripeTransfer>.Unknown(StripeAmbiguity.Timeout, null, 504);
        var r1 = await fx.Payouts.RunPayoutsAsync("store-h1", new RunCommercePayoutRequest("test"));
        r1.Result!.SendingCount.Should().Be(1);
        spy.CreateTransferCalls.Should().HaveCount(1);

        // Drop platform available balance below the confirmed-unsent transfer amount (4,600).
        spy.AvailableUsd = 1_000;
        var r2 = await fx.Payouts.RunPayoutsAsync("store-h1", new RunCommercePayoutRequest("test"));
        r2.IsError.Should().BeTrue();
        r2.Code.Should().Be(CommercePayoutService.InsufficientBalanceCode);
        r2.Result!.SendingCount.Should().Be(1);
        spy.CreateTransferCalls.Should().HaveCount(1);
        fx.Store.Instructions.Values.Should().ContainSingle(i => i.Status == "sending");
    }

    [Fact]
    public async Task Refund_inspects_provider_status_and_preserves_pending_across_credential_outage()
    {
        var spy = new RefundOverrideClient();
        var fx = new TestCommerceFixture(platformUsd: 100_000, ceilingMinor: 0, customStripeClient: spy);
        spy.Inner = new CommerceStripeClient(fx.Gateway);

        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-h3", "test"), "op:test");
        var payee = fx.AddActivePayee("store-h3", "test", reg.Result!.BindingId, "s-h3", "seller", "acct_h3");

        // Case A: Stripe returns status 'failed' -> no debit, no earning reversal, order stays paid.
        var ordFail = await fx.CreateAndPayOrderAsync("store-h3", "ord-h3-fail", 5_000, payee.Id);
        spy.NextCreateRefund = req => StripeCommerceOutcome<CommerceRefundResult>.Success(
            new CommerceRefundResult("re_fail_1", req.PaymentIntentId, req.AmountMinor, "usd", "failed", false,
                new Dictionary<string, string> { ["azoa_refund_id"] = req.RefundId }), 200, "req");
        var failRes = await fx.Refunds.RefundOrderAsync("store-h3", ordFail.OrderId, new CreateCommerceRefundRequest("ref-h3-fail"));
        failRes.IsError.Should().BeTrue();
        failRes.Result!.Status.Should().Be("failed");
        (await fx.Store.ListTenantFundsEventsAsync("store-h3", "test", reg.Result.BindingId)).Should().NotContain(e => e.Kind == "refund");
        (await fx.Store.ListEarningsByOrderAsync(ordFail.OrderId))[0].Status.Should().Be("held");
        (await fx.Store.GetOrderAsync(ordFail.OrderId))!.Status.Should().Be("paid");

        // Case B: Stripe returns status 'pending' -> persisted pending with StripeRefundId, no debit, no earning reversal.
        var ordPend = await fx.CreateAndPayOrderAsync("store-h3", "ord-h3-pend", 6_000, payee.Id);
        spy.NextCreateRefund = req => StripeCommerceOutcome<CommerceRefundResult>.Success(
            new CommerceRefundResult("re_pend_1", req.PaymentIntentId, req.AmountMinor, "usd", "pending", false,
                new Dictionary<string, string> { ["azoa_refund_id"] = req.RefundId }), 200, "req");
        var pendRes = await fx.Refunds.RefundOrderAsync("store-h3", ordPend.OrderId, new CreateCommerceRefundRequest("ref-h3-pend"));
        pendRes.IsError.Should().BeFalse();
        pendRes.Result!.Status.Should().Be("pending");
        pendRes.Result.StripeRefundId.Should().Be("re_pend_1");
        (await fx.Store.ListTenantFundsEventsAsync("store-h3", "test", reg.Result.BindingId)).Should().NotContain(e => e.Kind == "refund");
        (await fx.Store.ListEarningsByOrderAsync(ordPend.OrderId))[0].Status.Should().Be("held");

        // Credential outage on retry MUST NOT overwrite 'pending' back to 'awaiting_credentials'.
        fx.TailRefundRefusal = new CommerceCredentialRefusal(CommerceCredentialRefusalCode.KeyNotConfigured, "Offline.");
        var outageRes = await fx.Refunds.RefundOrderAsync("store-h3", ordPend.OrderId, new CreateCommerceRefundRequest("ref-h3-pend"));
        outageRes.IsError.Should().BeTrue();
        outageRes.Result!.Status.Should().Be("pending");
        (await fx.Store.GetRefundAsync(pendRes.Result.RefundId))!.Status.Should().Be("pending");
    }

    [Fact]
    public async Task Failed_transfer_reversal_keeps_refund_pending_and_retry_converges_to_succeeded()
    {
        var spy = new RefundOverrideClient();
        var fx = new TestCommerceFixture(platformUsd: 100_000, ceilingMinor: 0, customStripeClient: spy);
        spy.Inner = new CommerceStripeClient(fx.Gateway);

        var reg = await fx.SubProducts.RegisterBrokerSubProductAsync(new RegisterBrokerSubProductRequest("store-h2", "test"), "op:test");
        var conn = await fx.CreateOnboardedConnectedAccountAsync("seller-h2");
        var payee = fx.AddActivePayee("store-h2", "test", reg.Result!.BindingId, "seller-h2", "seller", conn);
        var ord = await fx.CreateAndPayOrderAsync("store-h2", "ord-h2", 10_000, payee.Id);
        await fx.Releases.ReleaseOrderEarningsAsync("store-h2", ord.OrderId);
        var payRes = await fx.Payouts.RunPayoutsAsync("store-h2", new RunCommercePayoutRequest("test"));
        payRes.Result!.PaidCount.Should().Be(1);

        string? capturedRefundId = null;
        string? capturedPiId = null;
        spy.NextCreateRefund = req =>
        {
            capturedRefundId = req.RefundId;
            capturedPiId = req.PaymentIntentId;
            return StripeCommerceOutcome<CommerceRefundResult>.Success(
                new CommerceRefundResult("re_h2_1", req.PaymentIntentId, req.AmountMinor, "usd", "succeeded", false,
                    new Dictionary<string, string> { ["azoa_refund_id"] = req.RefundId }), 200, "req");
        };
        spy.NextReverseTransfer = _ => StripeCommerceOutcome<StripeTransferReversal>.Unknown(StripeAmbiguity.Timeout, null, 504);

        var firstRef = await fx.Refunds.RefundOrderAsync("store-h2", ord.OrderId, new CreateCommerceRefundRequest("ref-h2"));
        firstRef.IsError.Should().BeTrue();
        firstRef.Code.Should().Be(AzoaErrorCodes.DependencyUnavailable);
        firstRef.Result!.Status.Should().Be("pending");
        firstRef.Result.ReversalsFailed.Should().Be(1);
        (await fx.Store.GetRefundAsync(firstRef.Result.RefundId))!.Status.Should().Be("pending");
        (await fx.Store.ListEarningsByOrderAsync(ord.OrderId))[0].Status.Should().Be("paid");
        fx.DispatchedCallbacks.Should().NotContain(c => c.EventType == CommerceRefundService.OrderRefundedCallbackType);

        // Retry once reversal succeeds: find-first matches succeeded refund, reverses transfer, and transitions refund to succeeded.
        spy.NextListRefunds = _ => StripeCommerceOutcome<CommerceRefundList>.Success(
            new CommerceRefundList(
                [new CommerceRefundResult("re_h2_1", capturedPiId!, 10_000, "usd", "succeeded", false,
                    new Dictionary<string, string> { ["azoa_refund_id"] = capturedRefundId! })],
                HasMore: false), 200, "req");
        spy.NextReverseTransfer = req => StripeCommerceOutcome<StripeTransferReversal>.Success(
            new StripeTransferReversal("trr_h2_1", req.TransferId, req.AmountMinorUnits), 200, "req");

        var retryRef = await fx.Refunds.RefundOrderAsync("store-h2", ord.OrderId, new CreateCommerceRefundRequest("ref-h2"));
        retryRef.IsError.Should().BeFalse();
        retryRef.Result!.Status.Should().Be("succeeded");
        retryRef.Result.ReversalsSucceeded.Should().Be(1);
        retryRef.Result.ReversalsFailed.Should().Be(0);
        (await fx.Store.GetRefundAsync(firstRef.Result.RefundId))!.Status.Should().Be("succeeded");
        (await fx.Store.ListEarningsByOrderAsync(ord.OrderId))[0].Status.Should().Be("reversed");
        fx.DispatchedCallbacks.Should().Contain(c => c.EventType == CommerceRefundService.OrderRefundedCallbackType);
    }

    private sealed class RefundOverrideClient : ICommerceStripeClient
    {
        public ICommerceStripeClient? Inner { get; set; }
        public Func<CommerceRefundRequest, StripeCommerceOutcome<CommerceRefundResult>>? NextCreateRefund { get; set; }
        public Func<string, StripeCommerceOutcome<CommerceRefundList>>? NextListRefunds { get; set; }
        public Func<CommerceReversalRequest, StripeCommerceOutcome<StripeTransferReversal>>? NextReverseTransfer { get; set; }

        public Task<CommerceCallResult<CommerceStripeBalance>> GetBalanceAsync(CommerceStripeContext context, CancellationToken ct = default)
            => Inner!.GetBalanceAsync(context, ct);
        public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetPlatformAccountAsync(CommerceStripeContext context, CancellationToken ct = default)
            => Inner!.GetPlatformAccountAsync(context, ct);
        public Task<CommerceCallResult<StripeConnectedAccount>> CreateConnectedAccountAsync(CommerceStripeContext context, CommerceAccountRequest request, CancellationToken ct = default)
            => Inner!.CreateConnectedAccountAsync(context, request, ct);
        public Task<CommerceCallResult<StripeConnectedAccount>> GetConnectedAccountAsync(CommerceStripeContext context, string accountId, CancellationToken ct = default)
            => Inner!.GetConnectedAccountAsync(context, accountId, ct);
        public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetConnectedAccountDiagnosticsAsync(CommerceStripeContext context, string accountId, CancellationToken ct = default)
            => Inner!.GetConnectedAccountDiagnosticsAsync(context, accountId, ct);
        public Task<CommerceCallResult<StripeAccountLink>> CreateAccountLinkAsync(CommerceStripeContext context, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default)
            => Inner!.CreateAccountLinkAsync(context, accountId, refreshUrl, returnUrl, ct);
        public Task<CommerceCallResult<CommerceCheckoutSessionResult>> CreateCheckoutSessionAsync(CommerceStripeContext context, CommerceCheckoutSessionRequest request, CancellationToken ct = default)
            => Inner!.CreateCheckoutSessionAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceCheckoutSessionResult>> GetCheckoutSessionAsync(CommerceStripeContext context, string sessionId, CancellationToken ct = default)
            => Inner!.GetCheckoutSessionAsync(context, sessionId, ct);
        public Task<CommerceCallResult<CommercePaymentIntentResult>> GetPaymentIntentAsync(CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default)
            => Inner!.GetPaymentIntentAsync(context, paymentIntentId, ct);
        public Task<CommerceCallResult<StripeTransfer>> CreateTransferAsync(CommerceStripeContext context, CommerceTransferRequest request, CancellationToken ct = default)
            => Inner!.CreateTransferAsync(context, request, ct);
        public Task<CommerceCallResult<StripeTransfer>> GetTransferAsync(CommerceStripeContext context, string transferId, CancellationToken ct = default)
            => Inner!.GetTransferAsync(context, transferId, ct);
        public Task<CommerceCallResult<StripeTransferList>> ListTransfersByGroupAsync(CommerceStripeContext context, string transferGroup, CancellationToken ct = default)
            => Inner!.ListTransfersByGroupAsync(context, transferGroup, ct);
        public Task<CommerceCallResult<StripeTransferReversal>> ReverseTransferAsync(CommerceStripeContext context, CommerceReversalRequest request, CancellationToken ct = default)
            => NextReverseTransfer is not null
                ? Task.FromResult(CommerceCallResult<StripeTransferReversal>.FromOutcome(NextReverseTransfer(request)))
                : Inner!.ReverseTransferAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceRefundResult>> CreateRefundAsync(CommerceStripeContext context, CommerceRefundRequest request, CancellationToken ct = default)
            => NextCreateRefund is not null
                ? Task.FromResult(CommerceCallResult<CommerceRefundResult>.FromOutcome(NextCreateRefund(request)))
                : Inner!.CreateRefundAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceRefundList>> ListRefundsByPaymentIntentAsync(CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default)
            => NextListRefunds is not null
                ? Task.FromResult(CommerceCallResult<CommerceRefundList>.FromOutcome(NextListRefunds(paymentIntentId)))
                : Inner!.ListRefundsByPaymentIntentAsync(context, paymentIntentId, ct);
        public Task<CommerceCallResult<CommerceCustomerResult>> CreateCustomerAsync(CommerceStripeContext context, CommerceCustomerRequest request, CancellationToken ct = default)
            => Inner!.CreateCustomerAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceSubscriptionCheckoutSessionResult>> CreateSubscriptionCheckoutSessionAsync(CommerceStripeContext context, CommerceSubscriptionCheckoutSessionRequest request, CancellationToken ct = default)
            => Inner!.CreateSubscriptionCheckoutSessionAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceSubscriptionResult>> GetSubscriptionAsync(CommerceStripeContext context, string subscriptionId, CancellationToken ct = default)
            => Inner!.GetSubscriptionAsync(context, subscriptionId, ct);
        public Task<CommerceCallResult<CommerceSubscriptionResult>> CancelSubscriptionAsync(CommerceStripeContext context, CommerceCancelSubscriptionRequest request, CancellationToken ct = default)
            => Inner!.CancelSubscriptionAsync(context, request, ct);
        public Task<CommerceCallResult<CommercePriceResult>> CreateRecurringPriceAsync(CommerceStripeContext context, CommerceCreateRecurringPriceRequest request, CancellationToken ct = default)
            => Inner!.CreateRecurringPriceAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceSubscriptionResult>> UpdateSubscriptionPriceAsync(CommerceStripeContext context, CommerceUpdateSubscriptionPriceRequest request, CancellationToken ct = default)
            => Inner!.UpdateSubscriptionPriceAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceBillingPortalSessionResult>> CreateBillingPortalSessionAsync(CommerceStripeContext context, CommerceBillingPortalSessionRequest request, CancellationToken ct = default)
            => Inner!.CreateBillingPortalSessionAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CreateHoldPaymentIntentAsync(CommerceStripeContext context, CommerceCreateHoldPaymentIntentRequest request, CancellationToken ct = default)
            => Inner!.CreateHoldPaymentIntentAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CapturePaymentIntentAsync(CommerceStripeContext context, CommerceCapturePaymentIntentRequest request, CancellationToken ct = default)
            => Inner!.CapturePaymentIntentAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CancelPaymentIntentAsync(CommerceStripeContext context, CommerceCancelPaymentIntentRequest request, CancellationToken ct = default)
            => Inner!.CancelPaymentIntentAsync(context, request, ct);
    }

    private sealed class FindFirstOverrideClient(StripeTransferList listResult) : ICommerceStripeClient
    {
        public ICommerceStripeClient? Inner { get; set; }
        public StripeTransferList ListResult { get; set; } = listResult;
        public long AvailableUsd { get; set; } = 100_000;
        public StripeCommerceOutcome<StripeTransfer>? CreateTransferOutcome { get; set; }
        public List<CommerceTransferRequest> CreateTransferCalls { get; } = [];

        public Task<CommerceCallResult<CommerceStripeBalance>> GetBalanceAsync(CommerceStripeContext context, CancellationToken ct = default)
            => Task.FromResult(CommerceCallResult<CommerceStripeBalance>.FromOutcome(
                StripeCommerceOutcome<CommerceStripeBalance>.Success(new CommerceStripeBalance([new("usd", AvailableUsd)], [], false), 200, "req")));

        public Task<CommerceCallResult<StripeTransferList>> ListTransfersByGroupAsync(CommerceStripeContext context, string transferGroup, CancellationToken ct = default)
            => Task.FromResult(CommerceCallResult<StripeTransferList>.FromOutcome(
                StripeCommerceOutcome<StripeTransferList>.Success(ListResult, 200, "req")));

        public Task<CommerceCallResult<StripeTransfer>> CreateTransferAsync(CommerceStripeContext context, CommerceTransferRequest request, CancellationToken ct = default)
        {
            CreateTransferCalls.Add(request);
            return Task.FromResult(CommerceCallResult<StripeTransfer>.FromOutcome(CreateTransferOutcome!));
        }

        public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetPlatformAccountAsync(CommerceStripeContext context, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<StripeConnectedAccount>> CreateConnectedAccountAsync(CommerceStripeContext context, CommerceAccountRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<StripeConnectedAccount>> GetConnectedAccountAsync(CommerceStripeContext context, string accountId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetConnectedAccountDiagnosticsAsync(CommerceStripeContext context, string accountId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<StripeAccountLink>> CreateAccountLinkAsync(CommerceStripeContext context, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommerceCheckoutSessionResult>> CreateCheckoutSessionAsync(CommerceStripeContext context, CommerceCheckoutSessionRequest request, CancellationToken ct = default)
            => Inner!.CreateCheckoutSessionAsync(context, request, ct);
        public Task<CommerceCallResult<CommerceCheckoutSessionResult>> GetCheckoutSessionAsync(CommerceStripeContext context, string sessionId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<CommercePaymentIntentResult>> GetPaymentIntentAsync(CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<StripeTransfer>> GetTransferAsync(CommerceStripeContext context, string transferId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CommerceCallResult<StripeTransferReversal>> ReverseTransferAsync(CommerceStripeContext context, CommerceReversalRequest request, CancellationToken ct = default) => throw new NotImplementedException();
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

    private sealed class DelegateHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }

    private sealed class StubHttpClientFactory(Func<HttpClient> factory) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => factory();
    }
}

internal sealed class TestCommerceFixture
{
    public const string DefaultPlatformAccount = "acct_test_platform";
    public string PlatformAccount { get; }
    public FakeStripeHandler Stripe { get; }
    public StripeCredentials HarnessCredentials { get; }
    public StripeCommerceGateway Gateway { get; }
    public ICommerceStripeClient StripeClient { get; }
    public InMemoryCommerceMoneyStore Store { get; }
    public CommerceBalanceReader Balances { get; }
    public TenantFundsService Funds { get; }
    public CommerceSubProductService SubProducts { get; }
    public CommerceProjectTrackingService ProjectTracking { get; }
    public CommerceOrderService Orders { get; }
    public CommerceOrderWebhookSink WebhookSink { get; }
    public CommerceReleaseService Releases { get; }
    public CommercePayoutService Payouts { get; }
    public CommerceRefundService Refunds { get; }
    public CommerceNodeKeyBreaker Breaker { get; }
    public CommerceAccountCheckCache Cache { get; }

    public CommerceCredentialRefusal? TailRefundRefusal { get; set; }
    public List<string> AccountWebhookSecrets { get; set; } = ["whsec_account_test"];
    public List<string> ConnectWebhookSecrets { get; set; } = ["whsec_connect_test"];
    public List<CommercePartnerCallbackEvent> DispatchedCallbacks { get; } = [];

    public TestCommerceFixture(
        long platformUsd = 100_000,
        long? ceilingMinor = 0,
        string platformAccount = DefaultPlatformAccount,
        ICommerceStripeClient? customStripeClient = null)
    {
        PlatformAccount = platformAccount;
        Stripe = new FakeStripeHandler { PlatformAccountId = platformAccount };
        Stripe.SetBalance("usd", platformUsd);
        HarnessCredentials = new StripeCredentials(FakeStripeHandler.BaseUrl, FakeStripeHandler.SecretKey, TimeSpan.FromSeconds(5), StampBrand: true);
        Gateway = new StripeCommerceGateway(Stripe.HttpClientFactory, NullLogger<StripeCommerceGateway>.Instance);
        StripeClient = customStripeClient ?? new CommerceStripeClient(Gateway);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Commerce:Stripe:ApiBaseUrl"] = FakeStripeHandler.BaseUrl,
            ["Commerce:Stripe:test:RestrictedKey"] = "rk_test_fixture_0001",
            ["Commerce:Stripe:test:BrokerAccountId"] = platformAccount,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<CommerceStripeNodeOptions>().Bind(config.GetSection(CommerceStripeNodeOptions.SectionName));
        services.AddSingleton(new CommerceStripeTestOverrides { AllowNonStripeApiBaseUrl = true });
        services.AddSingleton<CommerceStripeConfiguration>();
        var sp = services.BuildServiceProvider();
        var stripeConfig = sp.GetRequiredService<CommerceStripeConfiguration>();
        var clock = TimeProvider.System;
        Breaker = new CommerceNodeKeyBreaker(stripeConfig, new StubAccountProbe(platformAccount), clock, NullLogger<CommerceNodeKeyBreaker>.Instance);
        Cache = new CommerceAccountCheckCache(stripeConfig, clock);

        Store = new InMemoryCommerceMoneyStore();
        Balances = new CommerceBalanceReader(Store);
        Funds = new TenantFundsService(Store, Balances, clock);
        var resolver = new StubCredentialResolver(this);
        var eligibility = new StoreBackedEligibilityReader(Store);
        var moneyOptions = Options.Create(new CommerceMoneyOptions { UnitLiabilityCeilingMinor = ceilingMinor });

        var callbackRecorder = new RecordingCallbackDispatcher(DispatchedCallbacks);
        SubProducts = new CommerceSubProductService(Store, resolver, Funds, clock);
        ProjectTracking = new CommerceProjectTrackingService(Store, Balances, resolver, StripeClient);
        Orders = new CommerceOrderService(Store, resolver, StripeClient, clock);
        WebhookSink = new CommerceOrderWebhookSink(Store, Funds, clock, callbackRecorder);
        Releases = new CommerceReleaseService(Store, Funds);
        Payouts = new CommercePayoutService(Store, resolver, StripeClient, eligibility, Balances, Funds, moneyOptions, clock);
        Refunds = new CommerceRefundService(Store, resolver, StripeClient, Funds, clock, callbackRecorder);
    }

    private sealed class RecordingCallbackDispatcher(List<CommercePartnerCallbackEvent> sink) : ICommercePartnerCallbackDispatcher
    {
        public Task DispatchAsync(CommercePartnerCallbackEvent evt, CancellationToken ct = default)
        {
            sink.Add(evt);
            return Task.CompletedTask;
        }
    }

    public async Task<string> CreateOnboardedConnectedAccountAsync(string tag)
    {
        var created = await Gateway.CreateConnectedAccountAsync(
            HarnessCredentials,
            new CommerceAccountRequest("claim-" + tag, "subject-" + tag, "US", "acct-key-" + tag));
        var accountId = created.Value!.AccountId;
        Stripe.CompleteAccountOnboarding(accountId);
        return accountId;
    }

    public CommercePayee AddActivePayee(string subProductId, string env, string bindingId, string subject, string kind, string? connectedStripeId = null)
        => AddPayee(subProductId, env, bindingId, subject, kind, "active", connectedStripeId);

    public CommercePayee AddPayee(string subProductId, string env, string bindingId, string subject, string kind, string status, string? connectedStripeId = null)
    {
        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, bindingId);
        string? connectedRecordId = null;
        if (!string.IsNullOrWhiteSpace(connectedStripeId))
        {
            var conn = new CommerceConnectedAccount
            {
                Id = CommerceHashChain.NewKey(),
                Environment = env,
                PlatformAccountId = PlatformAccount,
                StripeAccountId = connectedStripeId,
                Subject = subject,
                IdentityStatus = "approved",
                CapabilityStatus = "active",
                CreatedAt = DateTimeOffset.UtcNow,
            };
            Store.ConnectedAccounts[conn.Id] = conn;
            connectedRecordId = CommerceRecordIds.Canonical(CommerceConnectedAccount.SchemaNameConst, conn.Id);
        }

        var payee = new CommercePayee
        {
            Id = CommerceHashChain.NewKey(),
            SubProductId = subProductId,
            Environment = env,
            BindingId = canonicalBinding,
            Subject = subject,
            Kind = kind,
            ConnectedAccountId = connectedRecordId,
            Status = status,
            AcceptedAt = status == "active" ? DateTimeOffset.UtcNow : null,
            Version = 0,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        Store.Payees[payee.Id] = payee;
        return payee;
    }

    public async Task<CreateCommerceOrderResponse> CreateAndPayOrderAsync(string subProductId, string reqKey, long amountMinor, string payeeId)
    {
        var orderRes = await Orders.CreateOrderAsync(subProductId, new CreateCommerceOrderRequest(
            Environment: "test",
            RequestKey: reqKey,
            Lines: [new CreateCommerceOrderLineRequest("sku-1", "Goods", amountMinor, 1, PayeeId: payeeId)],
            SuccessUrl: "https://example.test/ok",
            CancelUrl: "https://example.test/cancel"));
        orderRes.IsError.Should().BeFalse();

        Stripe.CompleteCheckoutSession(orderRes.Result!.CheckoutSessionId!, paid: true);
        var fetched = await Gateway.GetCheckoutSessionAsync(HarnessCredentials, orderRes.Result.CheckoutSessionId!);
        var evt = new VerifiedCommerceWebhookEvent(
            "evt_" + reqKey, CommerceOrderWebhookSink.EventType, "test", PlatformAccount, false,
            fetched.Value!.PaymentIntentId, orderRes.Result.CheckoutSessionId, null, "ch_" + reqKey,
            null, null, orderRes.Result.CheckoutSessionId, new Dictionary<string, string>(),
            fetched.Value, null, null, DateTimeOffset.UtcNow);
        var handled = await WebhookSink.HandleAsync(evt, CancellationToken.None);
        handled.Handled.Should().BeTrue();
        return orderRes.Result;
    }

    private CommerceStripeContext BuildContext(string bindingId, string mode, string env, CommerceCredentialPurpose purpose,
        CommerceTailKind? tailKind = null, CommerceParentRow? parent = null)
        => new(bindingId, mode, PlatformAccount, env, HarnessCredentials, purpose, tailKind, parent, Breaker, Cache);

    private sealed class StubAccountProbe(string accountId) : ICommerceStripeAccountProbe
    {
        public Task<CommerceAccountProbeResult> AccountOfAsync(StripeCredentials credentials, CancellationToken ct)
            => Task.FromResult(new CommerceAccountProbeResult(CommerceAccountProbeOutcome.Account, accountId));
    }

    private sealed class StubCredentialResolver(TestCommerceFixture fx) : ICommerceCredentialResolver
    {
        public async Task<CommerceCredentialResolution> ResolveForNewWorkAsync(string subProductId, string environment, CancellationToken ct = default)
        {
            var binding = (await fx.Store.ListBindingsBySubProductAsync(subProductId, ct))
                .FirstOrDefault(b => b.Environment == environment && b.State == "active");
            return binding is null
                ? CommerceCredentialResolution.Refused(CommerceCredentialRefusalCode.BindingNotFound, "No active binding.")
                : CommerceCredentialResolution.Of(fx.BuildContext(binding.Id, binding.Mode, environment, CommerceCredentialPurpose.NewWork));
        }

        public async Task<CommerceCredentialResolution> ResolveForRowAsync(CommerceBindingRow row, CancellationToken ct = default)
        {
            var binding = await fx.Store.GetBindingAsync(row.BindingId, ct);
            return binding is null || binding.State != "active"
                ? CommerceCredentialResolution.Refused(CommerceCredentialRefusalCode.BindingNotActive, "Binding not active.")
                : CommerceCredentialResolution.Of(fx.BuildContext(binding.Id, binding.Mode, row.Environment, CommerceCredentialPurpose.Row));
        }

        public async Task<CommerceCredentialResolution> ResolveForTailAsync(
            CommerceBindingRow tail, CommerceParentRow parent, CommerceTailKind kind, CancellationToken ct = default)
        {
            if (kind == CommerceTailKind.Refund && fx.TailRefundRefusal is { } refusal)
                return CommerceCredentialResolution.Refused(refusal);
            var binding = await fx.Store.GetBindingAsync(tail.BindingId, ct);
            if (binding is null)
                return CommerceCredentialResolution.Refused(CommerceCredentialRefusalCode.BindingNotFound, "Binding missing.");

            var parentKey = CommerceRecordIds.KeyOf(parent.Table, parent.RecordId);
            string? expectedStripeId = parent.Table switch
            {
                CommercePayment.SchemaNameConst => fx.Store.Payments.GetValueOrDefault(parentKey)?.StripePaymentIntentId,
                PayoutInstruction.SchemaNameConst => fx.Store.Instructions.GetValueOrDefault(parentKey)?.StripeTransferId,
                _ => null,
            };
            var pinnedParent = parent with { ExpectedStripeId = expectedStripeId ?? parent.ExpectedStripeId };
            return CommerceCredentialResolution.Of(fx.BuildContext(binding.Id, binding.Mode, tail.Environment, CommerceCredentialPurpose.Tail, kind, pinnedParent));
        }

        public Task<CommerceCredentialResolution> ResolveNodeAsync(string environment, CommerceNodeCommand command, CancellationToken ct = default)
            => Task.FromResult(CommerceCredentialResolution.Of(fx.BuildContext(CommerceStripeContext.NodeBindingId, CommerceModes.Broker, environment, CommerceCredentialPurpose.Node)));

        public IReadOnlyList<string> BrokerWebhookSecrets(string environment, CommerceBrokerEndpoint endpoint)
            => endpoint == CommerceBrokerEndpoint.Account ? fx.AccountWebhookSecrets : fx.ConnectWebhookSecrets;
    }

    private sealed class StoreBackedEligibilityReader(InMemoryCommerceMoneyStore store) : ICommercePayeeEligibilityReader
    {
        public async Task<CommercePayeeEligibility> IsEligibleForPayoutAsync(string payeeId, CancellationToken ct)
        {
            var payee = await store.GetPayeeAsync(payeeId, ct);
            if (payee is null) return new(false, "missing", "Payee missing.", false);
            var ok = payee.Status == "active" && !string.IsNullOrWhiteSpace(payee.ConnectedAccountId);
            return new(ok, payee.Status, ok ? "ok" : "not_active", ok);
        }

        public Task<CommercePayeeEligibility> EvaluateReadinessAsync(string payeeId, bool refreshFromStripe, CancellationToken ct)
            => IsEligibleForPayoutAsync(payeeId, ct);
    }
}

internal sealed class InMemoryCommerceMoneyStore : ICommerceMoneyStore
{
    public Dictionary<string, SubProductState> SubProducts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommerceCredentialBinding> Bindings { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommercePolicy> Policies { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, TenantFunds> Funds { get; } = new(StringComparer.Ordinal);
    public List<TenantFundsEvent> FundsEvents { get; } = [];
    public Dictionary<string, CommercePayee> Payees { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommerceConnectedAccount> ConnectedAccounts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommerceOrder> Orders { get; } = new(StringComparer.Ordinal);
    public List<CommerceOrderLine> OrderLines { get; } = [];
    public Dictionary<string, CommercePaymentClaim> Claims { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommercePayment> Payments { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommerceAllocation> Allocations { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommerceEarning> Earnings { get; } = new(StringComparer.Ordinal);
    public List<CommerceLedgerEvent> LedgerEvents { get; } = [];
    public Dictionary<string, CommerceRefund> Refunds { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, PayoutBatch> Batches { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, PayoutBatchPart> Parts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, PayoutInstruction> Instructions { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommerceHold> Holds { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommerceSubscription> Subscriptions { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CommerceHolonLink> HolonLinks { get; } = new(StringComparer.Ordinal);
    public List<StripeForeignObject> ForeignObjects { get; } = [];
    public int FailNextFundsEventCreates { get; set; }

    private static string K(string table, string id) => CommerceRecordIds.KeyOf(table, id);
    private static string C(string table, string id) => CommerceRecordIds.Canonical(table, id);

    public Task<SubProductState?> GetSubProductAsync(string subProductId, CancellationToken ct = default)
        => Task.FromResult(SubProducts.Values.FirstOrDefault(s => s.SubProductId == subProductId));

    public Task<IReadOnlyList<SubProductState>> ListSubProductsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SubProductState>>(SubProducts.Values.ToList());

    public Task<IReadOnlyList<SubProductState>> ListAllSubProductsAsync(int limit = 200, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<SubProductState>>(SubProducts.Values.Take(Math.Clamp(limit, 1, 1000)).ToList());

    public Task UpsertSubProductAsync(SubProductState row, CancellationToken ct = default)
    {
        var key = K(SubProductState.SchemaNameConst, row.Id);
        row.Id = key;
        SubProducts[key] = row;
        return Task.CompletedTask;
    }

    public Task<bool> TryCreateSubProductAsync(SubProductState row, CancellationToken ct = default)
    {
        var key = K(SubProductState.SchemaNameConst, row.Id);
        if (SubProducts.ContainsKey(key) || SubProducts.Values.Any(s => s.SubProductId == row.SubProductId))
            return Task.FromResult(false);
        row.Id = key;
        SubProducts[key] = row;
        return Task.FromResult(true);
    }

    public Task<bool> TryUpdateSubProductAsync(SubProductState row, long expectedVersion, CancellationToken ct = default)
    {
        var key = K(SubProductState.SchemaNameConst, row.Id);
        if (!SubProducts.TryGetValue(key, out var existing) || existing.Version != expectedVersion)
            return Task.FromResult(false);
        row.Id = key;
        row.Version = expectedVersion + 1;
        SubProducts[key] = row;
        return Task.FromResult(true);
    }

    public Task<CommerceCredentialBinding?> GetBindingAsync(string bindingId, CancellationToken ct = default)
        => Task.FromResult(Bindings.GetValueOrDefault(K(CommerceCredentialBinding.SchemaNameConst, bindingId)));

    public Task<IReadOnlyList<CommerceCredentialBinding>> ListBindingsBySubProductAsync(string subProductId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommerceCredentialBinding>>(Bindings.Values.Where(b => b.SubProductId == subProductId).ToList());

    public Task<IReadOnlyList<CommerceCredentialBinding>> ListAllBindingsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommerceCredentialBinding>>(Bindings.Values.ToList());

    public Task CreateBindingAsync(CommerceCredentialBinding row, CancellationToken ct = default)
    {
        var key = K(CommerceCredentialBinding.SchemaNameConst, row.Id);
        row.Id = key;
        Bindings[key] = row;
        return Task.CompletedTask;
    }

    public Task<CommercePolicy?> GetLatestPolicyAsync(string subProductId, CancellationToken ct = default)
        => Task.FromResult(Policies.Values.Where(p => p.SubProductId == subProductId).OrderByDescending(p => p.PolicyVersion).FirstOrDefault());

    public Task<CommercePolicy?> GetPolicyVersionAsync(string subProductId, long version, CancellationToken ct = default)
        => Task.FromResult(Policies.Values.FirstOrDefault(p => p.SubProductId == subProductId && p.PolicyVersion == version));

    public Task CreatePolicyAsync(CommercePolicy row, CancellationToken ct = default)
    {
        var key = K(CommercePolicy.SchemaNameConst, row.Id);
        row.Id = key;
        Policies[key] = row;
        return Task.CompletedTask;
    }

    public Task<TenantFunds?> GetTenantFundsAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default)
    {
        var cb = C(CommerceCredentialBinding.SchemaNameConst, bindingId);
        return Task.FromResult(Funds.Values.FirstOrDefault(f => f.SubProductId == subProductId && f.Environment == environment && f.BindingId == cb));
    }

    public Task EnsureTenantFundsAsync(TenantFunds row, CancellationToken ct = default)
    {
        var cb = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (!Funds.Values.Any(f => f.SubProductId == row.SubProductId && f.Environment == row.Environment && f.BindingId == cb))
        {
            var key = K(TenantFunds.SchemaNameConst, row.Id);
            row.Id = key;
            row.BindingId = cb;
            Funds[key] = row;
        }
        return Task.CompletedTask;
    }

    public Task<bool> TryBumpTenantFundsVersionAsync(
        string subProductId, string environment, string bindingId, long expectedVersion, DateTimeOffset updatedAt, CancellationToken ct = default)
    {
        var cb = C(CommerceCredentialBinding.SchemaNameConst, bindingId);
        var existing = Funds.Values.FirstOrDefault(f => f.SubProductId == subProductId && f.Environment == environment && f.BindingId == cb);
        if (existing is null || existing.Version != expectedVersion)
            return Task.FromResult(false);
        existing.Version = expectedVersion + 1;
        existing.UpdatedAt = updatedAt;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<TenantFundsEvent>> ListTenantFundsEventsAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default)
    {
        var cb = C(CommerceCredentialBinding.SchemaNameConst, bindingId);
        return Task.FromResult<IReadOnlyList<TenantFundsEvent>>(
            FundsEvents.Where(e => e.SubProductId == subProductId && e.Environment == environment && e.BindingId == cb)
                .OrderBy(e => e.Sequence).ToList());
    }

    public Task<IReadOnlyList<TenantFundsEvent>> ListTenantFundsEventsByScopeAsync(string subProductId, string environment, string sourceType, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TenantFundsEvent>>(
            FundsEvents.Where(e => e.SubProductId == subProductId && e.Environment == environment && e.SourceType == sourceType)
                .OrderBy(e => e.Sequence).ToList());

    public Task<bool> TryCreateTenantFundsEventAsync(TenantFundsEvent row, CancellationToken ct = default)
    {
        if (FailNextFundsEventCreates > 0)
        {
            FailNextFundsEventCreates--;
            return Task.FromResult(false);
        }
        if (FundsEvents.Any(e => e.SubProductId == row.SubProductId && e.Environment == row.Environment && e.Kind == row.Kind && e.StripeRef == row.StripeRef))
            return Task.FromResult(false);
        row.Id = K(TenantFundsEvent.SchemaNameConst, row.Id);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        FundsEvents.Add(row);
        return Task.FromResult(true);
    }

    public Task<CommercePayee?> GetPayeeAsync(string payeeId, CancellationToken ct = default)
        => Task.FromResult(Payees.GetValueOrDefault(K(CommercePayee.SchemaNameConst, payeeId)));

    public Task<CommerceConnectedAccount?> GetConnectedAccountAsync(string connectedAccountId, CancellationToken ct = default)
        => Task.FromResult(ConnectedAccounts.GetValueOrDefault(K(CommerceConnectedAccount.SchemaNameConst, connectedAccountId)));

    public Task<IReadOnlyList<CommercePayee>> ListPayeesBySubProductAsync(string subProductId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommercePayee>>(Payees.Values.Where(p => p.SubProductId == subProductId).ToList());

    public Task<IReadOnlyList<CommercePayee>> ListPayeesByScopeAsync(string subProductId, string environment, int limit = 500, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommercePayee>>(Payees.Values
            .Where(p => p.SubProductId == subProductId && p.Environment == environment)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToList());

    public Task<IReadOnlyList<CommercePayee>> ListAllPayeesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommercePayee>>(Payees.Values.ToList());

    public Task UpdatePayeeStatusAsync(string payeeId, string status, long expectedVersion, CancellationToken ct = default)
    {
        if (Payees.TryGetValue(K(CommercePayee.SchemaNameConst, payeeId), out var payee) && payee.Version == expectedVersion)
        {
            payee.Status = status;
            payee.Version++;
        }
        return Task.CompletedTask;
    }

    public Task<CommerceOrder?> GetOrderAsync(string orderId, CancellationToken ct = default)
        => Task.FromResult(Orders.GetValueOrDefault(K(CommerceOrder.SchemaNameConst, orderId)));

    public Task<CommerceOrder?> FindOrderByRequestKeyAsync(string subProductId, string environment, string requestKey, CancellationToken ct = default)
        => Task.FromResult(Orders.Values.FirstOrDefault(o => o.SubProductId == subProductId && o.Environment == environment && o.RequestKey == requestKey));

    public Task<IReadOnlyList<CommerceOrder>> ListOrdersBySubProductAsync(string subProductId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommerceOrder>>(Orders.Values.Where(o => o.SubProductId == subProductId).ToList());

    public Task<IReadOnlyList<CommerceOrder>> ListAllOrdersAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommerceOrder>>(Orders.Values.ToList());

    public Task CreateOrderAsync(CommerceOrder row, CancellationToken ct = default)
    {
        var key = K(CommerceOrder.SchemaNameConst, row.Id);
        row.Id = key;
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        Orders[key] = row;
        return Task.CompletedTask;
    }

    public Task UpdateOrderStatusAsync(string orderId, string status, CancellationToken ct = default)
    {
        if (Orders.TryGetValue(K(CommerceOrder.SchemaNameConst, orderId), out var order))
        {
            order.Status = status;
            order.Version++;
        }
        return Task.CompletedTask;
    }

    public Task CreateOrderLineAsync(CommerceOrderLine row, CancellationToken ct = default)
    {
        row.Id = K(CommerceOrderLine.SchemaNameConst, row.Id);
        row.OrderId = C(CommerceOrder.SchemaNameConst, row.OrderId);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null) row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        if (row.AttributedPayeeId is not null) row.AttributedPayeeId = C(CommercePayee.SchemaNameConst, row.AttributedPayeeId);
        OrderLines.Add(row);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CommerceOrderLine>> ListOrderLinesAsync(string orderId, CancellationToken ct = default)
    {
        var co = C(CommerceOrder.SchemaNameConst, orderId);
        return Task.FromResult<IReadOnlyList<CommerceOrderLine>>(OrderLines.Where(l => l.OrderId == co).OrderBy(l => l.LineNo).ToList());
    }

    public Task<CommercePaymentClaim?> GetClaimByOrderAsync(string orderId, CancellationToken ct = default)
    {
        var co = C(CommerceOrder.SchemaNameConst, orderId);
        return Task.FromResult(Claims.Values.FirstOrDefault(c => c.OrderId == co));
    }

    public Task<CommercePaymentClaim?> FindClaimByCheckoutSessionAsync(string environment, string stripeAccountId, string sessionId, CancellationToken ct = default)
        => Task.FromResult(Claims.Values.FirstOrDefault(c => c.Environment == environment && c.StripeAccountId == stripeAccountId && c.StripeCheckoutSessionId == sessionId));

    public Task<CommercePaymentClaim?> FindClaimByPaymentIntentAsync(string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default)
        => Task.FromResult(Claims.Values.FirstOrDefault(c => c.Environment == environment && c.StripeAccountId == stripeAccountId && c.StripePaymentIntentId == paymentIntentId));

    public Task CreatePaymentClaimAsync(CommercePaymentClaim row, CancellationToken ct = default)
    {
        var key = K(CommercePaymentClaim.SchemaNameConst, row.Id);
        row.Id = key;
        row.OrderId = C(CommerceOrder.SchemaNameConst, row.OrderId);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        Claims[key] = row;
        return Task.CompletedTask;
    }

    public Task UpdatePaymentClaimAsync(string claimId, string status, string? checkoutSessionId, string? paymentIntentId, CancellationToken ct = default)
    {
        if (Claims.TryGetValue(K(CommercePaymentClaim.SchemaNameConst, claimId), out var claim))
        {
            claim.Status = status;
            if (checkoutSessionId is not null) claim.StripeCheckoutSessionId = checkoutSessionId;
            if (paymentIntentId is not null) claim.StripePaymentIntentId = paymentIntentId;
            claim.Version++;
        }
        return Task.CompletedTask;
    }

    public Task<CommercePayment?> FindPaymentByOrderAsync(string orderId, CancellationToken ct = default)
    {
        var co = C(CommerceOrder.SchemaNameConst, orderId);
        return Task.FromResult(Payments.Values.FirstOrDefault(p => p.OrderId == co));
    }

    public Task<CommercePayment?> FindPaymentByIntentAsync(string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default)
        => Task.FromResult(Payments.Values.FirstOrDefault(p => p.Environment == environment && p.StripeAccountId == stripeAccountId && p.StripePaymentIntentId == paymentIntentId));

    public Task<bool> TryCreatePaymentAsync(CommercePayment row, CancellationToken ct = default)
    {
        if (Payments.Values.Any(p => p.Environment == row.Environment && p.StripeAccountId == row.StripeAccountId && p.StripePaymentIntentId == row.StripePaymentIntentId))
            return Task.FromResult(false);
        var key = K(CommercePayment.SchemaNameConst, row.Id);
        row.Id = key;
        row.OrderId = C(CommerceOrder.SchemaNameConst, row.OrderId);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        Payments[key] = row;
        return Task.FromResult(true);
    }

    public Task UpdatePaymentStatusAsync(string paymentId, string status, CancellationToken ct = default)
    {
        if (Payments.TryGetValue(K(CommercePayment.SchemaNameConst, paymentId), out var payment))
        {
            payment.Status = status;
            payment.Version++;
        }
        return Task.CompletedTask;
    }

    public Task CreateAllocationAsync(CommerceAllocation row, CancellationToken ct = default)
    {
        TryCreateAllocationAsync(row, ct);
        return Task.CompletedTask;
    }

    public Task<bool> TryCreateAllocationAsync(CommerceAllocation row, CancellationToken ct = default)
    {
        var key = K(CommerceAllocation.SchemaNameConst, row.Id);
        if (Allocations.ContainsKey(key))
            return Task.FromResult(false);
        row.Id = key;
        row.OrderId = C(CommerceOrder.SchemaNameConst, row.OrderId);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.OrderLineId is not null) row.OrderLineId = C(CommerceOrderLine.SchemaNameConst, row.OrderLineId);
        if (row.PayeeId is not null) row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        Allocations[key] = row;
        return Task.FromResult(true);
    }

    public Task<CommerceEarning?> GetEarningByAllocationAsync(string allocationId, CancellationToken ct = default)
    {
        var ca = C(CommerceAllocation.SchemaNameConst, allocationId);
        return Task.FromResult(Earnings.Values.FirstOrDefault(e => e.AllocationId == ca));
    }

    public Task<IReadOnlyList<CommerceEarning>> ListEarningsByOrderAsync(string orderId, CancellationToken ct = default)
    {
        var co = C(CommerceOrder.SchemaNameConst, orderId);
        return Task.FromResult<IReadOnlyList<CommerceEarning>>(Earnings.Values.Where(e => e.OrderId == co).ToList());
    }

    public Task<IReadOnlyList<CommerceEarning>> ListEarningsByScopeAndStatusAsync(string subProductId, string environment, string bindingId, string status, CancellationToken ct = default)
    {
        var cb = C(CommerceCredentialBinding.SchemaNameConst, bindingId);
        return Task.FromResult<IReadOnlyList<CommerceEarning>>(
            Earnings.Values.Where(e => e.SubProductId == subProductId && e.Environment == environment && e.BindingId == cb && e.Status == status).ToList());
    }

    public Task<IReadOnlyList<CommerceEarning>> ListEarningsByPayeeAsync(string payeeId, CancellationToken ct = default)
    {
        var cp = C(CommercePayee.SchemaNameConst, payeeId);
        return Task.FromResult<IReadOnlyList<CommerceEarning>>(Earnings.Values.Where(e => e.PayeeId == cp).ToList());
    }

    public Task CreateEarningAsync(CommerceEarning row, CancellationToken ct = default)
    {
        TryCreateEarningAsync(row, ct);
        return Task.CompletedTask;
    }

    public Task<bool> TryCreateEarningAsync(CommerceEarning row, CancellationToken ct = default)
    {
        var key = K(CommerceEarning.SchemaNameConst, row.Id);
        var ca = C(CommerceAllocation.SchemaNameConst, row.AllocationId);
        if (Earnings.ContainsKey(key) || Earnings.Values.Any(e => e.AllocationId == ca))
            return Task.FromResult(false);
        row.Id = key;
        row.AllocationId = ca;
        row.OrderId = C(CommerceOrder.SchemaNameConst, row.OrderId);
        row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        Earnings[key] = row;
        return Task.FromResult(true);
    }

    public Task UpdateEarningStatusAsync(string earningId, string status, CancellationToken ct = default)
    {
        if (Earnings.TryGetValue(K(CommerceEarning.SchemaNameConst, earningId), out var earning))
        {
            earning.Status = status;
            earning.Version++;
        }
        return Task.CompletedTask;
    }

    public Task<bool> TryUpdateEarningStatusAsync(string earningId, string expectedStatus, string newStatus, CancellationToken ct = default)
    {
        if (!Earnings.TryGetValue(K(CommerceEarning.SchemaNameConst, earningId), out var earning)
            || !string.Equals(earning.Status, expectedStatus, StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }
        earning.Status = newStatus;
        earning.Version++;
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<CommerceLedgerEvent>> ListLedgerEventsByScopeAsync(string subProductId, string environment, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommerceLedgerEvent>>(
            LedgerEvents.Where(e => e.SubProductId == subProductId && e.Environment == environment).OrderBy(e => e.Sequence).ToList());

    public Task<IReadOnlyList<CommerceLedgerEvent>> ListLedgerEventsByPayeeAsync(string payeeId, CancellationToken ct = default)
    {
        var cp = C(CommercePayee.SchemaNameConst, payeeId);
        return Task.FromResult<IReadOnlyList<CommerceLedgerEvent>>(LedgerEvents.Where(e => e.PayeeId == cp).OrderBy(e => e.Sequence).ToList());
    }

    public Task<bool> TryCreateLedgerEventAsync(CommerceLedgerEvent row, CancellationToken ct = default)
    {
        if (LedgerEvents.Any(e => e.SubProductId == row.SubProductId && e.Environment == row.Environment && e.IdempotencyKey == row.IdempotencyKey))
            return Task.FromResult(false);
        row.Id = K(CommerceLedgerEvent.SchemaNameConst, row.Id);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null) row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        if (row.EarningId is not null) row.EarningId = C(CommerceEarning.SchemaNameConst, row.EarningId);
        if (row.OrderId is not null) row.OrderId = C(CommerceOrder.SchemaNameConst, row.OrderId);
        LedgerEvents.Add(row);
        return Task.FromResult(true);
    }

    public Task<CommerceRefund?> GetRefundAsync(string refundId, CancellationToken ct = default)
        => Task.FromResult(Refunds.GetValueOrDefault(K(CommerceRefund.SchemaNameConst, refundId)));

    public Task<CommerceRefund?> FindRefundByRequestKeyAsync(string orderId, string requestKey, CancellationToken ct = default)
    {
        var co = C(CommerceOrder.SchemaNameConst, orderId);
        return Task.FromResult(Refunds.Values.FirstOrDefault(r => r.OrderId == co && r.RequestKey == requestKey));
    }

    public Task<IReadOnlyList<CommerceRefund>> ListRefundsByOrderAsync(string orderId, CancellationToken ct = default)
    {
        var co = C(CommerceOrder.SchemaNameConst, orderId);
        return Task.FromResult<IReadOnlyList<CommerceRefund>>(Refunds.Values.Where(r => r.OrderId == co).ToList());
    }

    public Task CreateRefundAsync(CommerceRefund row, CancellationToken ct = default)
    {
        var key = K(CommerceRefund.SchemaNameConst, row.Id);
        row.Id = key;
        row.OrderId = C(CommerceOrder.SchemaNameConst, row.OrderId);
        row.PaymentId = C(CommercePayment.SchemaNameConst, row.PaymentId);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        Refunds[key] = row;
        return Task.CompletedTask;
    }

    public Task UpdateRefundAsync(string refundId, string status, string? stripeRefundId, CancellationToken ct = default)
    {
        if (Refunds.TryGetValue(K(CommerceRefund.SchemaNameConst, refundId), out var refund))
        {
            refund.Status = status;
            if (stripeRefundId is not null) refund.StripeRefundId = stripeRefundId;
            refund.Version++;
        }
        return Task.CompletedTask;
    }

    public Task CreatePayoutBatchAsync(PayoutBatch row, CancellationToken ct = default)
    {
        var key = K(PayoutBatch.SchemaNameConst, row.Id);
        row.Id = key;
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        Batches[key] = row;
        return Task.CompletedTask;
    }

    public Task UpdatePayoutBatchStatusAsync(string batchId, string status, CancellationToken ct = default)
    {
        if (Batches.TryGetValue(K(PayoutBatch.SchemaNameConst, batchId), out var batch))
        {
            batch.Status = status;
            batch.Version++;
        }
        return Task.CompletedTask;
    }

    public Task CreatePayoutBatchPartAsync(PayoutBatchPart row, CancellationToken ct = default)
    {
        var key = K(PayoutBatchPart.SchemaNameConst, row.Id);
        row.Id = key;
        row.BatchId = C(PayoutBatch.SchemaNameConst, row.BatchId);
        Parts[key] = row;
        return Task.CompletedTask;
    }

    public Task UpdatePayoutBatchPartStatusAsync(string partId, string status, CancellationToken ct = default)
    {
        if (Parts.TryGetValue(K(PayoutBatchPart.SchemaNameConst, partId), out var part))
        {
            part.Status = status;
            part.Version++;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PayoutInstruction>> ListPayoutInstructionsByScopeAsync(string subProductId, string environment, string bindingId, CancellationToken ct = default)
    {
        var cb = C(CommerceCredentialBinding.SchemaNameConst, bindingId);
        return Task.FromResult<IReadOnlyList<PayoutInstruction>>(
            Instructions.Values.Where(i => i.SubProductId == subProductId && i.Environment == environment && i.BindingId == cb).ToList());
    }

    public Task<IReadOnlyList<PayoutInstruction>> ListPayoutInstructionsByPayeeAsync(string payeeId, CancellationToken ct = default)
    {
        var cp = C(CommercePayee.SchemaNameConst, payeeId);
        return Task.FromResult<IReadOnlyList<PayoutInstruction>>(Instructions.Values.Where(i => i.PayeeId == cp).ToList());
    }

    public Task<IReadOnlyList<PayoutInstruction>> ListAllPayoutInstructionsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PayoutInstruction>>(Instructions.Values.ToList());

    public Task CreatePayoutInstructionAsync(PayoutInstruction row, CancellationToken ct = default)
    {
        var key = K(PayoutInstruction.SchemaNameConst, row.Id);
        row.Id = key;
        row.PartId = C(PayoutBatchPart.SchemaNameConst, row.PartId);
        row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        Instructions[key] = row;
        return Task.CompletedTask;
    }

    public Task UpdatePayoutInstructionAsync(string instructionId, string status, string? stripeTransferId, CancellationToken ct = default)
    {
        if (Instructions.TryGetValue(K(PayoutInstruction.SchemaNameConst, instructionId), out var inst))
        {
            inst.Status = status;
            if (stripeTransferId is not null) inst.StripeTransferId = stripeTransferId;
            inst.Version++;
        }
        return Task.CompletedTask;
    }

    public Task<CommerceHold?> GetHoldAsync(string holdId, CancellationToken ct = default)
        => Task.FromResult(Holds.GetValueOrDefault(K(CommerceHold.SchemaNameConst, holdId)));

    public Task<CommerceHold?> FindHoldByPaymentIntentAsync(string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default)
        => Task.FromResult(Holds.Values.FirstOrDefault(h =>
            h.Environment == environment && h.StripeAccountId == stripeAccountId && h.PaymentIntentId == paymentIntentId));

    public Task<CommerceHold?> FindHoldByExternalRefAsync(string brokerId, string subProductId, string environment, string externalReferenceId, CancellationToken ct = default)
        => Task.FromResult(Holds.Values.FirstOrDefault(h =>
            h.BrokerId == brokerId && h.SubProductId == subProductId && h.Environment == environment && h.ExternalReferenceId == externalReferenceId));

    public Task<IReadOnlyList<CommerceHold>> ListHoldsByScopeAsync(string subProductId, string environment, int limit = 200, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommerceHold>>(Holds.Values
            .Where(h => h.SubProductId == subProductId && h.Environment == environment)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToList());

    public Task<bool> ExistsHoldByPaymentIntentIdAsync(string environment, string stripeAccountId, string paymentIntentId, CancellationToken ct = default)
        => Task.FromResult(!string.IsNullOrWhiteSpace(paymentIntentId) && Holds.Values.Any(h =>
            h.Environment == environment && h.StripeAccountId == stripeAccountId && h.PaymentIntentId == paymentIntentId));

    public Task<bool> TryCreateHoldAsync(CommerceHold row, CancellationToken ct = default)
    {
        var key = K(CommerceHold.SchemaNameConst, row.Id);
        if (Holds.ContainsKey(key)
            || Holds.Values.Any(h => h.Environment == row.Environment && h.StripeAccountId == row.StripeAccountId && h.PaymentIntentId == row.PaymentIntentId)
            || Holds.Values.Any(h => h.BrokerId == row.BrokerId && h.SubProductId == row.SubProductId && h.Environment == row.Environment && h.ExternalReferenceId == row.ExternalReferenceId))
            return Task.FromResult(false);
        row.Id = key;
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null) row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        Holds[key] = row;
        return Task.FromResult(true);
    }

    public Task<bool> TryUpdateHoldAsync(CommerceHold row, long expectedVersion, CancellationToken ct = default)
    {
        var key = K(CommerceHold.SchemaNameConst, row.Id);
        if (!Holds.TryGetValue(key, out var existing) || existing.Version != expectedVersion)
            return Task.FromResult(false);
        row.Id = key;
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null) row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        row.Version = expectedVersion + 1;
        Holds[key] = row;
        return Task.FromResult(true);
    }

    public Task<CommerceSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct = default)
        => Task.FromResult(Subscriptions.GetValueOrDefault(K(CommerceSubscription.SchemaNameConst, subscriptionId)));

    public Task<CommerceSubscription?> FindSubscriptionByStripeIdAsync(string environment, string stripeAccountId, string stripeSubscriptionId, CancellationToken ct = default)
        => Task.FromResult(Subscriptions.Values.FirstOrDefault(s =>
            s.Environment == environment && s.StripeAccountId == stripeAccountId && s.StripeSubscriptionId == stripeSubscriptionId));

    public Task<CommerceSubscription?> FindSubscriptionByCheckoutSessionAsync(string environment, string stripeAccountId, string stripeCheckoutSessionId, CancellationToken ct = default)
        => Task.FromResult(Subscriptions.Values.FirstOrDefault(s =>
            s.Environment == environment && s.StripeAccountId == stripeAccountId && s.StripeCheckoutSessionId == stripeCheckoutSessionId));

    public Task<CommerceSubscription?> FindSubscriptionByExternalRefAsync(string brokerId, string subProductId, string environment, string externalReferenceId, CancellationToken ct = default)
        => Task.FromResult(Subscriptions.Values.FirstOrDefault(s =>
            s.BrokerId == brokerId && s.SubProductId == subProductId && s.Environment == environment && s.ExternalReferenceId == externalReferenceId));

    public Task<IReadOnlyList<CommerceSubscription>> ListSubscriptionsByScopeAsync(string subProductId, string environment, int limit = 200, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CommerceSubscription>>(Subscriptions.Values
            .Where(s => s.SubProductId == subProductId && s.Environment == environment)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToList());

    public Task<bool> ExistsSubscriptionByCheckoutSessionIdAsync(string environment, string stripeAccountId, string stripeCheckoutSessionId, CancellationToken ct = default)
        => Task.FromResult(!string.IsNullOrWhiteSpace(stripeCheckoutSessionId) && Subscriptions.Values.Any(s =>
            s.Environment == environment && s.StripeAccountId == stripeAccountId && s.StripeCheckoutSessionId == stripeCheckoutSessionId));

    public Task<bool> ExistsSubscriptionByStripeIdAsync(string environment, string stripeAccountId, string stripeSubscriptionId, CancellationToken ct = default)
        => Task.FromResult(!string.IsNullOrWhiteSpace(stripeSubscriptionId) && Subscriptions.Values.Any(s =>
            s.Environment == environment && s.StripeAccountId == stripeAccountId && s.StripeSubscriptionId == stripeSubscriptionId));

    public Task<bool> TryCreateSubscriptionAsync(CommerceSubscription row, CancellationToken ct = default)
    {
        var key = K(CommerceSubscription.SchemaNameConst, row.Id);
        if (Subscriptions.ContainsKey(key)
            || (!string.IsNullOrWhiteSpace(row.StripeSubscriptionId) && Subscriptions.Values.Any(s =>
                s.Environment == row.Environment && s.StripeAccountId == row.StripeAccountId && s.StripeSubscriptionId == row.StripeSubscriptionId))
            || (!string.IsNullOrWhiteSpace(row.StripeCheckoutSessionId) && Subscriptions.Values.Any(s =>
                s.Environment == row.Environment && s.StripeAccountId == row.StripeAccountId && s.StripeCheckoutSessionId == row.StripeCheckoutSessionId))
            || Subscriptions.Values.Any(s =>
                s.BrokerId == row.BrokerId && s.SubProductId == row.SubProductId && s.Environment == row.Environment && s.ExternalReferenceId == row.ExternalReferenceId))
            return Task.FromResult(false);
        row.Id = key;
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null) row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        Subscriptions[key] = row;
        return Task.FromResult(true);
    }

    public Task<bool> TryUpdateSubscriptionAsync(CommerceSubscription row, long expectedVersion, CancellationToken ct = default)
    {
        var key = K(CommerceSubscription.SchemaNameConst, row.Id);
        if (!Subscriptions.TryGetValue(key, out var existing) || existing.Version != expectedVersion)
            return Task.FromResult(false);
        row.Id = key;
        row.BindingId = C(CommerceCredentialBinding.SchemaNameConst, row.BindingId);
        if (row.PayeeId is not null) row.PayeeId = C(CommercePayee.SchemaNameConst, row.PayeeId);
        row.Version = expectedVersion + 1;
        Subscriptions[key] = row;
        return Task.FromResult(true);
    }

    public Task<CommerceHolonLink?> GetHolonLinkByEntityAsync(string entityKind, string entityId, string environment, CancellationToken ct = default)
        => Task.FromResult(HolonLinks.Values.FirstOrDefault(l =>
            l.EntityKind == entityKind && l.EntityId == entityId && l.Environment == environment));

    public Task<IReadOnlyList<CommerceHolonLink>> ListHolonLinksByHolonAsync(string holonId, CancellationToken ct = default)
    {
        var ch = C(global::AZOA.WebAPI.Persistence.SurrealDb.Models.Holon.SchemaNameConst, holonId);
        return Task.FromResult<IReadOnlyList<CommerceHolonLink>>(HolonLinks.Values.Where(l => l.HolonId == ch).ToList());
    }

    public Task UpsertHolonLinkAsync(CommerceHolonLink row, CancellationToken ct = default)
    {
        var key = K(CommerceHolonLink.SchemaNameConst, row.Id);
        row.Id = key;
        row.HolonId = C(global::AZOA.WebAPI.Persistence.SurrealDb.Models.Holon.SchemaNameConst, row.HolonId);
        if (row.ParentHolonId is not null) row.ParentHolonId = C(global::AZOA.WebAPI.Persistence.SurrealDb.Models.Holon.SchemaNameConst, row.ParentHolonId);
        HolonLinks[key] = row;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StripeForeignObject>> ListForeignObjectsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<StripeForeignObject>>(ForeignObjects.ToList());
}
