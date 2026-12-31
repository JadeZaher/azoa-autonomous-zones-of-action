// SPDX-License-Identifier: UNLICENSED

using System.Text;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Providers.Stripe.Ownership;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Disputes;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Ownership;
using AZOA.WebAPI.Services.Commerce.Refunds;
using AZOA.WebAPI.Services.Commerce.Subscriptions;
using AZOA.WebAPI.Services.Commerce.Webhooks;
using AZOA.WebAPI.Services.Notifications;
using AZOA.WebAPI.Tests.Commerce.Money;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Tests.Commerce.Webhooks;

public sealed class CommerceLifecycleSinkTests
{
    private const string Env = "test";
    private const string BrokerAccount = "acct_broker_test";
    private const string SubProductId = "sp_marketplace";
    private const string BindingId = "bind_001";
    private const string WebhookSecret = "whsec_lifecycle_test_0001";
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    // ── Dispute Sink ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Dispute_created_marks_hold_disputed_projects_dispatches_callback_and_alerts()
    {
        var store = new InMemoryCommerceMoneyStore();
        await SeedHoldAsync(store, "pi_disp_1", "captured", 5000, capturedMinor: 5000);

        var callbacks = new List<CommercePartnerCallbackEvent>();
        var alerts = new List<OperatorAlert>();
        var projector = new Mock<ICommerceHolonProjector>();

        var sink = new CommerceDisputeWebhookSink(
            store,
            new RecordingCallbackDispatcher(callbacks),
            projector.Object,
            new RecordingAlertSink(alerts),
            new FixedTimeProvider(Now));

        var evt = MakeEvent(
            eventId: "evt_dp_created",
            eventType: CommerceDisputeWebhookSink.DisputeCreatedEvent,
            paymentIntentId: "pi_disp_1",
            chargeId: "ch_1",
            disputeId: "dp_1",
            objectStatus: "needs_response",
            objectAmountMinor: 5000,
            objectReason: "fraudulent");

        var result = await sink.HandleAsync(evt, CancellationToken.None);

        result.Handled.Should().BeTrue();
        var updated = await store.GetHoldAsync("pi_disp_1");
        updated!.Status.Should().Be("disputed");
        updated.Version.Should().Be(1);
        projector.Verify(p => p.ProjectEscrowHoldAsync(
            It.Is<CommerceEscrowHoldProjection>(h => h.HoldId == "pi_disp_1" && h.Status == "disputed"),
            It.IsAny<CancellationToken>()), Times.Once);
        callbacks.Should().ContainSingle(c => c.EventType == CommerceDisputeWebhookSink.CallbackCreatedType && c.SubProductId == SubProductId);
        alerts.Should().ContainSingle(a => a.Severity == "critical" && a.Key == $"commerce-dispute:{SubProductId}:dp_1");
    }

    [Fact]
    public async Task Dispute_closed_won_restores_captured_without_alert()
    {
        var store = new InMemoryCommerceMoneyStore();
        await SeedHoldAsync(store, "pi_disp_won", "disputed", 5000, capturedMinor: 5000);

        var callbacks = new List<CommercePartnerCallbackEvent>();
        var alerts = new List<OperatorAlert>();
        var sink = new CommerceDisputeWebhookSink(
            store,
            new RecordingCallbackDispatcher(callbacks),
            operatorAlerts: new RecordingAlertSink(alerts),
            clock: new FixedTimeProvider(Now));

        var evt = MakeEvent(
            eventId: "evt_dp_won",
            eventType: CommerceDisputeWebhookSink.DisputeClosedEvent,
            paymentIntentId: "pi_disp_won",
            disputeId: "dp_won",
            objectStatus: "won",
            objectAmountMinor: 5000);

        var result = await sink.HandleAsync(evt, CancellationToken.None);

        result.Handled.Should().BeTrue();
        (await store.GetHoldAsync("pi_disp_won"))!.Status.Should().Be("captured");
        callbacks.Should().ContainSingle(c => c.EventType == CommerceDisputeWebhookSink.CallbackClosedType);
        alerts.Should().BeEmpty();
    }

    [Fact]
    public async Task Dispute_closed_lost_keeps_schema_valid_disputed_sets_charged_back_marker_and_alerts()
    {
        var store = new InMemoryCommerceMoneyStore();
        await SeedHoldAsync(store, "pi_disp_lost", "disputed", 5000, capturedMinor: 5000);

        var callbacks = new List<CommercePartnerCallbackEvent>();
        var alerts = new List<OperatorAlert>();
        var sink = new CommerceDisputeWebhookSink(
            store,
            new RecordingCallbackDispatcher(callbacks),
            operatorAlerts: new RecordingAlertSink(alerts),
            clock: new FixedTimeProvider(Now));

        var evt = MakeEvent(
            eventId: "evt_dp_lost",
            eventType: CommerceDisputeWebhookSink.DisputeClosedEvent,
            paymentIntentId: "pi_disp_lost",
            disputeId: "dp_lost",
            objectStatus: "lost",
            objectAmountMinor: 5000,
            objectReason: "product_not_received");

        var result = await sink.HandleAsync(evt, CancellationToken.None);

        result.Handled.Should().BeTrue();
        var hold = await store.GetHoldAsync("pi_disp_lost");
        hold!.Status.Should().Be("disputed");
        hold.LastError.Should().Be("charged_back");
        callbacks.Should().ContainSingle(c => c.EventType == CommerceDisputeWebhookSink.CallbackClosedType);
        alerts.Should().ContainSingle(a => a.Severity == "critical" && a.Key == $"commerce-dispute:{SubProductId}:dp_lost");
    }

    // ── Subscription Sink ─────────────────────────────────────────────────────

    [Fact]
    public async Task Subscription_webhook_updates_status_via_checkout_session_fallback_and_backfills_stripe_id()
    {
        var store = new InMemoryCommerceMoneyStore();
        await store.TryCreateSubscriptionAsync(new CommerceSubscription
        {
            Id = "subint_1",
            BrokerId = BrokerAccount,
            SubProductId = SubProductId,
            Environment = Env,
            BindingId = BindingId,
            StripeAccountId = BrokerAccount,
            ExternalReferenceId = "ext_sub_1",
            StripeSubscriptionId = null,
            StripeCheckoutSessionId = "cs_sub_1",
            Status = "pending",
            AmountMinor = 2900,
            Currency = "usd",
            Version = 0,
            CreatedAt = Now.AddMinutes(-5),
            UpdatedAt = Now.AddMinutes(-5),
        });

        var callbacks = new List<CommercePartnerCallbackEvent>();
        var projector = new Mock<ICommerceHolonProjector>();
        var sink = new CommerceSubscriptionWebhookSink(
            store,
            new RecordingCallbackDispatcher(callbacks),
            projector.Object,
            new FixedTimeProvider(Now));

        var evt = MakeEvent(
            eventId: "evt_sub_act",
            eventType: CommerceSubscriptionWebhookSink.SubscriptionCreatedEvent,
            checkoutSessionId: "cs_sub_1",
            subscriptionId: "sub_stripe_1",
            objectStatus: "active",
            objectAmountMinor: 2900);

        var result = await sink.HandleAsync(evt, CancellationToken.None);

        result.Handled.Should().BeTrue();
        var sub = await store.GetSubscriptionAsync("subint_1");
        sub!.Status.Should().Be("active");
        sub.StripeSubscriptionId.Should().Be("sub_stripe_1");
        callbacks.Should().ContainSingle(c => c.EventType == CommerceSubscriptionWebhookSink.CallbackUpdatedType);
        projector.Verify(p => p.ProjectSubscriptionAsync(
            It.Is<CommerceSubscriptionProjection>(s => s.SubscriptionId == "subint_1" && s.Status == "active"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Invoice_payment_failed_and_subscription_deleted_transition_and_callback()
    {
        var store = new InMemoryCommerceMoneyStore();
        await store.TryCreateSubscriptionAsync(new CommerceSubscription
        {
            Id = "subint_2",
            BrokerId = BrokerAccount,
            SubProductId = SubProductId,
            Environment = Env,
            BindingId = BindingId,
            StripeAccountId = BrokerAccount,
            ExternalReferenceId = "ext_sub_2",
            StripeSubscriptionId = "sub_stripe_2",
            Status = "active",
            AmountMinor = 1500,
            Currency = "usd",
            Version = 0,
            CreatedAt = Now.AddDays(-1),
            UpdatedAt = Now.AddDays(-1),
        });

        var callbacks = new List<CommercePartnerCallbackEvent>();
        var sink = new CommerceSubscriptionWebhookSink(
            store,
            new RecordingCallbackDispatcher(callbacks),
            clock: new FixedTimeProvider(Now));

        await sink.HandleAsync(MakeEvent(
            eventId: "evt_inv_fail",
            eventType: CommerceSubscriptionWebhookSink.InvoicePaymentFailedEvent,
            subscriptionId: "sub_stripe_2",
            invoiceId: "in_fail_1",
            objectAmountMinor: 1500), CancellationToken.None);

        (await store.GetSubscriptionAsync("subint_2"))!.Status.Should().Be("past_due");
        callbacks.Should().ContainSingle(c => c.EventType == CommerceSubscriptionWebhookSink.CallbackInvoicePaymentFailedType);

        await sink.HandleAsync(MakeEvent(
            eventId: "evt_sub_del",
            eventType: CommerceSubscriptionWebhookSink.SubscriptionDeletedEvent,
            subscriptionId: "sub_stripe_2",
            objectStatus: "canceled"), CancellationToken.None);

        (await store.GetSubscriptionAsync("subint_2"))!.Status.Should().Be("canceled");
        callbacks.Should().ContainSingle(c => c.EventType == CommerceSubscriptionWebhookSink.CallbackCanceledType);
    }

    // ── External Refund & Transfer Reversal Sink ──────────────────────────────

    [Fact]
    public async Task Charge_refunded_updates_hold_monotonically_and_dispatches_callback()
    {
        var store = new InMemoryCommerceMoneyStore();
        await SeedHoldAsync(store, "pi_ref_1", "captured", 5000, capturedMinor: 5000);

        var callbacks = new List<CommercePartnerCallbackEvent>();
        var sink = new CommerceExternalRefundWebhookSink(
            store,
            new RecordingCallbackDispatcher(callbacks),
            clock: new FixedTimeProvider(Now));

        // Partial refund
        await sink.HandleAsync(MakeEvent(
            eventId: "evt_ref_part",
            eventType: CommerceExternalRefundWebhookSink.ChargeRefundedEvent,
            paymentIntentId: "pi_ref_1",
            refundId: "re_1",
            objectAmountMinor: 2000), CancellationToken.None);

        var partial = await store.GetHoldAsync("pi_ref_1");
        partial!.RefundedMinor.Should().Be(2000);
        partial.Status.Should().Be("partially_refunded");

        // Out-of-order smaller amount must NOT regress RefundedMinor
        await sink.HandleAsync(MakeEvent(
            eventId: "evt_ref_old",
            eventType: CommerceExternalRefundWebhookSink.ChargeRefundedEvent,
            paymentIntentId: "pi_ref_1",
            objectAmountMinor: 1000), CancellationToken.None);

        (await store.GetHoldAsync("pi_ref_1"))!.RefundedMinor.Should().Be(2000);

        // Full refund
        await sink.HandleAsync(MakeEvent(
            eventId: "evt_ref_full",
            eventType: CommerceExternalRefundWebhookSink.ChargeRefundedEvent,
            paymentIntentId: "pi_ref_1",
            refundId: "re_2",
            objectAmountMinor: 5000), CancellationToken.None);

        var full = await store.GetHoldAsync("pi_ref_1");
        full!.RefundedMinor.Should().Be(5000);
        full.Status.Should().Be("refunded");
        callbacks.Should().HaveCount(3);
        callbacks.Should().OnlyContain(c => c.EventType == CommerceExternalRefundWebhookSink.CallbackOrderRefundedType);
    }

    [Fact]
    public async Task Transfer_reversed_dispatches_callback_and_warning_alert_for_owned_hold()
    {
        var store = new InMemoryCommerceMoneyStore();
        await SeedHoldAsync(store, "pi_tr_1", "captured", 5000, capturedMinor: 5000);

        var callbacks = new List<CommercePartnerCallbackEvent>();
        var alerts = new List<OperatorAlert>();
        var sink = new CommerceExternalRefundWebhookSink(
            store,
            new RecordingCallbackDispatcher(callbacks),
            operatorAlerts: new RecordingAlertSink(alerts),
            clock: new FixedTimeProvider(Now));

        var result = await sink.HandleAsync(MakeEvent(
            eventId: "evt_tr_rev",
            eventType: CommerceExternalRefundWebhookSink.TransferReversedEvent,
            transferId: "tr_1",
            transferGroup: "azoa-hold-pi_tr_1",
            objectAmountMinor: 1200), CancellationToken.None);

        result.Handled.Should().BeTrue();
        callbacks.Should().ContainSingle(c => c.EventType == CommerceExternalRefundWebhookSink.CallbackPayoutReversedType && c.SubProductId == SubProductId);
        alerts.Should().ContainSingle(a => a.Severity == "warning" && a.Key == $"commerce-payout-reversed:{SubProductId}:tr_1");
    }

    // ── WebhookService parsing + transfer.reversed ownership gating ───────────

    [Fact]
    public async Task WebhookService_parses_extended_fields_and_gates_transfer_reversed_ownership()
    {
        var store = new InMemoryCommerceMoneyStore();
        await SeedHoldAsync(store, "pi_owned", "captured", 5000, capturedMinor: 5000);

        var received = new List<VerifiedCommerceWebhookEvent>();
        var service = BuildWebhookService(store, received);

        // Foreign transfer.reversed must be quarantined and NOT reach sinks.
        var foreignBody = """
            {"id":"evt_tr_foreign","type":"transfer.reversed","livemode":false,"data":{"object":{"id":"tr_foreign","object":"transfer","transfer_group":"unrelated-group","amount":900,"status":"reversed"}}}
            """;
        var foreignOutcome = await service.HandleAsync(Env, CommerceBrokerEndpoint.Account, foreignBody, Sign(foreignBody));
        foreignOutcome.Disposition.Should().Be(CommerceWebhookDisposition.QuarantinedForeign);
        received.Should().BeEmpty();

        // Owned hold transfer.reversed passes ownership gate and populates extended fields.
        var ownedBody = """
            {"id":"evt_tr_owned","type":"transfer.reversed","livemode":false,"data":{"object":{"id":"tr_owned","object":"transfer","transfer_group":"azoa-hold-pi_owned","amount":1200,"reason":"chargeback"}}}
            """;
        var ownedOutcome = await service.HandleAsync(Env, CommerceBrokerEndpoint.Account, ownedBody, Sign(ownedBody));
        ownedOutcome.Disposition.Should().Be(CommerceWebhookDisposition.Processed);
        received.Should().ContainSingle();
        received[0].TransferId.Should().Be("tr_owned");
        received[0].TransferGroup.Should().Be("azoa-hold-pi_owned");
        received[0].ObjectAmountMinor.Should().Be(1200);
        received[0].ObjectReason.Should().Be("chargeback");
    }

    [Fact]
    public async Task WebhookService_parses_dispute_and_invoice_fields()
    {
        var store = new InMemoryCommerceMoneyStore();
        var received = new List<VerifiedCommerceWebhookEvent>();
        var ownership = new Mock<IStripeObjectOwnership>();
        ownership.Setup(o => o.IsGoodsOwnedAsync(Env, BrokerAccount, "pi_d1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<bool>.Success(true));
        var subOwnership = ownership.As<ICommerceSubscriptionOwnership>();
        subOwnership.Setup(o => o.IsSubscriptionOwnedAsync(Env, BrokerAccount, "sub_inv_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<bool>.Success(true));

        var stripe = new Mock<ICommerceStripeClient>();
        stripe.Setup(s => s.GetPaymentIntentAsync(It.IsAny<CommerceStripeContext>(), "pi_d1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCallResult<CommercePaymentIntentResult>.FromOutcome(
                StripeCommerceOutcome<CommercePaymentIntentResult>.Success(
                    new CommercePaymentIntentResult("pi_d1", 5000, 5000, "usd", "succeeded", "ch_1", null, false, new Dictionary<string, string>()))));

        var service = BuildWebhookService(store, received, ownership.Object, stripe.Object);

        var disputeBody = """
            {"id":"evt_dp_parse","type":"charge.dispute.created","livemode":false,"data":{"object":{"id":"dp_parse","object":"dispute","payment_intent":"pi_d1","charge":"ch_1","status":"needs_response","amount":4500,"reason":"fraudulent"}}}
            """;
        var dOutcome = await service.HandleAsync(Env, CommerceBrokerEndpoint.Account, disputeBody, Sign(disputeBody));
        dOutcome.Disposition.Should().Be(CommerceWebhookDisposition.Processed);
        received.Last().DisputeId.Should().Be("dp_parse");
        received.Last().ObjectStatus.Should().Be("needs_response");
        received.Last().ObjectAmountMinor.Should().Be(4500);
        received.Last().ObjectReason.Should().Be("fraudulent");

        var invoiceBody = """
            {"id":"evt_inv_parse","type":"invoice.paid","livemode":false,"data":{"object":{"id":"in_parse","object":"invoice","subscription":"sub_inv_1","status":"paid","amount_paid":2900}}}
            """;
        var iOutcome = await service.HandleAsync(Env, CommerceBrokerEndpoint.Account, invoiceBody, Sign(invoiceBody));
        iOutcome.Disposition.Should().Be(CommerceWebhookDisposition.Processed);
        received.Last().InvoiceId.Should().Be("in_parse");
        received.Last().SubscriptionId.Should().Be("sub_inv_1");
        received.Last().ObjectStatus.Should().Be("paid");
        received.Last().ObjectAmountMinor.Should().Be(2900);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static async Task SeedHoldAsync(
        InMemoryCommerceMoneyStore store, string holdId, string status, long amountMinor, long capturedMinor = 0)
    {
        await store.TryCreateHoldAsync(new CommerceHold
        {
            Id = holdId,
            BrokerId = BrokerAccount,
            SubProductId = SubProductId,
            Environment = Env,
            BindingId = BindingId,
            StripeAccountId = BrokerAccount,
            ExternalReferenceId = $"ext_{holdId}",
            PaymentIntentId = holdId,
            ChargeId = $"ch_{holdId}",
            AmountMinor = amountMinor,
            CapturedMinor = capturedMinor,
            Currency = "usd",
            Status = status,
            TransferGroup = $"azoa-hold-{holdId}",
            Version = 0,
            CreatedAt = Now.AddHours(-1),
            UpdatedAt = Now.AddHours(-1),
            ExpiresAt = Now.AddDays(6),
        });
    }

    private static VerifiedCommerceWebhookEvent MakeEvent(
        string eventId,
        string eventType,
        string? paymentIntentId = null,
        string? checkoutSessionId = null,
        string? chargeId = null,
        string? refundId = null,
        string? transferId = null,
        string? subscriptionId = null,
        string? invoiceId = null,
        string? disputeId = null,
        string? objectStatus = null,
        long? objectAmountMinor = null,
        string? objectReason = null,
        string? transferGroup = null) =>
        new(
            EventId: eventId,
            EventType: eventType,
            Environment: Env,
            StripeAccountId: BrokerAccount,
            Livemode: false,
            PaymentIntentId: paymentIntentId,
            CheckoutSessionId: checkoutSessionId,
            ConnectedAccountId: null,
            ChargeId: chargeId,
            RefundId: refundId,
            TransferId: transferId,
            ObjectId: disputeId ?? invoiceId ?? transferId ?? refundId ?? paymentIntentId,
            Hints: new Dictionary<string, string>(),
            CheckoutSession: null,
            PaymentIntent: null,
            AccountDiagnostics: null,
            ReceivedAt: Now,
            PlatformAccountId: BrokerAccount,
            SubscriptionId: subscriptionId,
            InvoiceId: invoiceId,
            DisputeId: disputeId,
            ObjectStatus: objectStatus,
            ObjectAmountMinor: objectAmountMinor,
            ObjectReason: objectReason,
            TransferGroup: transferGroup);

    private static CommerceWebhookService BuildWebhookService(
        ICommerceMoneyStore moneyStore,
        List<VerifiedCommerceWebhookEvent> received,
        IStripeObjectOwnership? ownership = null,
        ICommerceStripeClient? stripe = null)
    {
        var resolver = new Mock<ICommerceCredentialResolver>();
        resolver.Setup(r => r.BrokerWebhookSecrets(Env, CommerceBrokerEndpoint.Account))
            .Returns([WebhookSecret]);
        resolver.Setup(r => r.ResolveNodeAsync(Env, CommerceNodeCommand.WebhookRefetchBeforeOwnership, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCredentialResolution.Of(CreateNodeContext()));

        var webhookStore = new Mock<ICommerceWebhookStore>();
        webhookStore.Setup(s => s.AdmitAsync(It.IsAny<CommerceWebhookEvent>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CommerceWebhookEvent row, CancellationToken _) =>
                AZOAResult<CommerceWebhookAdmission>.Success(new(row, true)));
        webhookStore.Setup(s => s.UpdateStatusAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, string status, CancellationToken _) =>
                AZOAResult<CommerceWebhookEvent>.Success(new CommerceWebhookEvent { Id = id, Status = status }));

        var executor = new Mock<ISurrealExecutor>();
        executor.Setup(e => e.QueryAsync<StripeForeignObject>(It.IsAny<SurrealQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StripeForeignObject { Count = 1 }]);

        var recorder = new CommerceForeignObjectRecorder(executor.Object);
        var sink = new CapturingSink(received);

        return new CommerceWebhookService(
            resolver.Object,
            stripe ?? new Mock<ICommerceStripeClient>().Object,
            ownership ?? new Mock<IStripeObjectOwnership>().Object,
            webhookStore.Object,
            recorder,
            [sink],
            NullLogger<CommerceWebhookService>.Instance,
            new FixedTimeProvider(Now),
            breaker: null,
            moneyStore: moneyStore);
    }

    private static CommerceStripeContext CreateNodeContext()
    {
        var monitor = new Mock<IOptionsMonitor<CommerceStripeNodeOptions>>();
        monitor.Setup(m => m.CurrentValue).Returns(new CommerceStripeNodeOptions());
        var cfg = new CommerceStripeConfiguration(monitor.Object, NullLogger<CommerceStripeConfiguration>.Instance, new CommerceStripeTestOverrides());
        var probe = new Mock<ICommerceStripeAccountProbe>();
        probe.Setup(p => p.AccountOfAsync(It.IsAny<StripeCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommerceAccountProbeResult(CommerceAccountProbeOutcome.Account, BrokerAccount));
        var breaker = new CommerceNodeKeyBreaker(cfg, probe.Object, TimeProvider.System, NullLogger<CommerceNodeKeyBreaker>.Instance);
        var cache = new CommerceAccountCheckCache(cfg, TimeProvider.System);
        var creds = new StripeCredentials("https://api.stripe.com", "rk_test_fake", TimeSpan.FromSeconds(5));
        return new CommerceStripeContext(
            CommerceStripeContext.NodeBindingId, CommerceModes.Broker, BrokerAccount, Env, creds,
            CommerceCredentialPurpose.Node, null, null, breaker, cache);
    }

    private static string Sign(string rawBody)
    {
        var timestamp = Now.ToUnixTimeSeconds();
        var signedPayload = $"{timestamp}.{rawBody}";
        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(WebhookSecret));
        var sig = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(signedPayload))).ToLowerInvariant();
        return $"t={timestamp},v1={sig}";
    }

    private sealed class CapturingSink(List<VerifiedCommerceWebhookEvent> sink) : ICommerceWebhookEventSink
    {
        public bool Handles(string eventType) => true;

        public Task<CommerceWebhookHandleResult> HandleAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
        {
            sink.Add(evt);
            return Task.FromResult(CommerceWebhookHandleResult.Ok);
        }
    }

    private sealed class RecordingCallbackDispatcher(List<CommercePartnerCallbackEvent> sink) : ICommercePartnerCallbackDispatcher
    {
        public Task DispatchAsync(CommercePartnerCallbackEvent evt, CancellationToken ct = default)
        {
            sink.Add(evt);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingAlertSink(List<OperatorAlert> sink) : IOperatorAlertSink
    {
        public Task SendAsync(OperatorAlert alert, CancellationToken ct = default)
        {
            sink.Add(alert);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
