// SPDX-License-Identifier: UNLICENSED

using System.Text;
using AZOA.WebAPI.Controllers;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Providers.Stripe.Ownership;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Ownership;
using AZOA.WebAPI.Services.Commerce.Webhooks;
using AZOA.WebAPI.Services.Fiat;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SurrealForge.Client.Query;

namespace AZOA.WebAPI.Tests.Commerce.Webhooks;

public sealed class CommerceWebhookTests
{
    private const string CurrentSecret = "whsec_current_test_secret_0001";
    private const string PreviousSecret = "whsec_previous_test_secret_0002";
    private const string PlatformAccount = "acct_platform_test";
    private const string ConnectedAccount = "acct_connected_01";

    private static readonly DateTimeOffset FixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Empty_webhook_secrets_returns_500_and_never_skips_verification()
    {
        var harness = new Harness { Secrets = [] };
        var body = CheckoutCompletedBody("evt_no_secrets", "cs_test_1", "pi_test_1", livemode: false);
        var controller = harness.CreateController(body, Sign(body, CurrentSecret));

        var result = await controller.Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status500InternalServerError);
        harness.Store.Events.Should().BeEmpty();
        harness.Stripe.Calls.Should().BeEmpty();
        harness.Sink.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Invalid_signature_returns_400()
    {
        var harness = new Harness();
        var body = CheckoutCompletedBody("evt_bad_sig", "cs_test_1", "pi_test_1", livemode: false);
        var controller = harness.CreateController(body, Sign(body, "whsec_wrong_secret"));

        var result = await controller.Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        harness.Store.Events.Should().BeEmpty();
        harness.Sink.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Valid_rotated_previous_secret_is_accepted()
    {
        var harness = new Harness { Secrets = [CurrentSecret, PreviousSecret] };
        harness.Store.OwnedSessions.Add("cs_test_rot");
        harness.Stripe.Sessions["cs_test_rot"] = MakeSession("cs_test_rot", "pi_test_rot", livemode: false);
        var body = CheckoutCompletedBody("evt_rotated", "cs_test_rot", "pi_test_rot", livemode: false);
        var controller = harness.CreateController(body, Sign(body, PreviousSecret));

        var result = await controller.Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        harness.Sink.Received.Should().ContainSingle(e => e.EventId == "evt_rotated");
    }

    [Fact]
    public async Task Connect_event_on_account_endpoint_returns_400()
    {
        var harness = new Harness();
        var body = CheckoutCompletedBody("evt_wrong_ep_1", "cs_test_1", "pi_test_1", livemode: false, account: ConnectedAccount);
        var controller = harness.CreateController(body, Sign(body, CurrentSecret));

        var result = await controller.Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        harness.Store.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Account_event_on_connect_endpoint_returns_400()
    {
        var harness = new Harness();
        var body = CheckoutCompletedBody("evt_wrong_ep_2", "cs_test_1", "pi_test_1", livemode: false);
        var controller = harness.CreateController(body, Sign(body, CurrentSecret));

        var result = await controller.Connect("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        harness.Store.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task Test_mode_event_on_live_endpoint_returns_202_and_records_ignored_wrong_mode()
    {
        var harness = new Harness();
        var body = CheckoutCompletedBody("evt_wrong_mode", "cs_test_1", "pi_test_1", livemode: false);
        var controller = harness.CreateController(body, Sign(body, CurrentSecret));

        var result = await controller.Account("live", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        harness.Store.Events.Values.Should().ContainSingle(e =>
            e.StripeEventId == "evt_wrong_mode"
            && e.Environment == "live"
            && e.Status == CommerceWebhookStatuses.IgnoredWrongMode);
        harness.Stripe.Calls.Should().BeEmpty();
        harness.Sink.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Duplicate_already_processed_event_returns_200_without_calling_stripe_or_sinks()
    {
        var harness = new Harness();
        harness.Store.OwnedSessions.Add("cs_test_dup");
        harness.Stripe.Sessions["cs_test_dup"] = MakeSession("cs_test_dup", "pi_test_dup", livemode: false);
        var body = CheckoutCompletedBody("evt_dup", "cs_test_dup", "pi_test_dup", livemode: false);
        var sig = Sign(body, CurrentSecret);

        var first = await harness.CreateController(body, sig).Account("test", CancellationToken.None);
        StatusOf(first).Should().Be(StatusCodes.Status200OK);
        harness.Stripe.Calls.Should().HaveCount(1);
        harness.Sink.Received.Should().HaveCount(1);

        var second = await harness.CreateController(body, sig).Account("test", CancellationToken.None);
        StatusOf(second).Should().Be(StatusCodes.Status200OK);
        harness.Stripe.Calls.Should().HaveCount(1);
        harness.Sink.Received.Should().HaveCount(1);
    }

    [Fact]
    public async Task Unknown_checkout_session_is_quarantined_and_never_dispatched()
    {
        var harness = new Harness();
        harness.Stripe.Sessions["cs_foreign_1"] = MakeSession("cs_foreign_1", "pi_foreign_1", livemode: false);
        var body = CheckoutCompletedBody("evt_foreign_cs", "cs_foreign_1", "pi_foreign_1", livemode: false);

        var result = await harness.CreateController(body, Sign(body, CurrentSecret)).Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        harness.Store.Events.Values.Should().ContainSingle(e =>
            e.StripeEventId == "evt_foreign_cs"
            && e.Status == CommerceWebhookStatuses.QuarantinedForeign);
        harness.ForeignRecorded.Should().ContainSingle();
        harness.Sink.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Unlinked_checkout_session_with_goods_claim_metadata_requests_retry_and_processes_once_linked()
    {
        var harness = new Harness();
        harness.Stripe.Sessions["cs_racing_1"] = MakeSession(
            "cs_racing_1",
            "pi_racing_1",
            livemode: false,
            metadata: new Dictionary<string, string>
            {
                ["azoa_rail"] = "goods",
                ["azoa_claim_id"] = "clm_racing_1",
            });
        var body = CheckoutCompletedBody("evt_racing_cs", "cs_racing_1", "pi_racing_1", livemode: false);
        var sig = Sign(body, CurrentSecret);

        var first = await harness.CreateController(body, sig).Account("test", CancellationToken.None);
        StatusOf(first).Should().Be(StatusCodes.Status500InternalServerError);
        harness.Store.Events.Values.Should().ContainSingle(e =>
            e.StripeEventId == "evt_racing_cs"
            && e.Status == CommerceWebhookStatuses.Failed);
        harness.ForeignRecorded.Should().BeEmpty();
        harness.Sink.Received.Should().BeEmpty();

        // Simulate UpdatePaymentClaimAsync committing before Stripe retries.
        harness.Store.OwnedSessions.Add("cs_racing_1");
        var retry = await harness.CreateController(body, sig).Account("test", CancellationToken.None);
        StatusOf(retry).Should().Be(StatusCodes.Status200OK);
        harness.Store.Events.Values.Should().ContainSingle(e =>
            e.StripeEventId == "evt_racing_cs"
            && e.Status == CommerceWebhookStatuses.Processed);
        harness.Sink.Received.Should().ContainSingle(e => e.EventId == "evt_racing_cs");
    }

    [Fact]
    public async Task Unknown_charge_refunded_is_quarantined_and_never_dispatched()
    {
        var harness = new Harness();
        harness.Ownership.OwnedIntents.Clear();
        var body = ChargeRefundedBody("evt_foreign_refund", "ch_foreign_1", "pi_foreign_2", livemode: false);

        var result = await harness.CreateController(body, Sign(body, CurrentSecret)).Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        harness.Store.Events.Values.Should().ContainSingle(e =>
            e.StripeEventId == "evt_foreign_refund"
            && e.Status == CommerceWebhookStatuses.QuarantinedForeign);
        harness.ForeignRecorded.Should().ContainSingle();
        harness.Stripe.Calls.Should().BeEmpty();
        harness.Sink.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Owned_checkout_session_refetches_and_dispatches_server_session_to_sink()
    {
        var harness = new Harness();
        var fetched = MakeSession("cs_owned_1", "pi_owned_1", livemode: false, amountTotalMinor: 4250);
        harness.Store.OwnedSessions.Add("cs_owned_1");
        harness.Stripe.Sessions["cs_owned_1"] = fetched;
        var body = CheckoutCompletedBody("evt_owned_cs", "cs_owned_1", "pi_owned_1", livemode: false);

        var result = await harness.CreateController(body, Sign(body, CurrentSecret)).Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        harness.Stripe.Calls.Should().ContainSingle(c => c == "GetCheckoutSession:cs_owned_1");
        harness.Sink.Received.Should().ContainSingle(e =>
            e.EventId == "evt_owned_cs"
            && e.CheckoutSession != null
            && e.CheckoutSession.AmountTotalMinor == 4250
            && e.PaymentIntentId == "pi_owned_1");
        harness.Store.Events.Values.Should().ContainSingle(e =>
            e.StripeEventId == "evt_owned_cs"
            && e.Status == CommerceWebhookStatuses.Processed);
    }

    [Fact]
    public async Task Retryable_sink_result_returns_500_so_stripe_retries()
    {
        var harness = new Harness();
        harness.Store.OwnedSessions.Add("cs_retry_1");
        harness.Stripe.Sessions["cs_retry_1"] = MakeSession("cs_retry_1", "pi_retry_1", livemode: false);
        harness.Sink.NextResult = CommerceWebhookHandleResult.Retry("Transient sink failure.");
        var body = CheckoutCompletedBody("evt_retry_sink", "cs_retry_1", "pi_retry_1", livemode: false);

        var result = await harness.CreateController(body, Sign(body, CurrentSecret)).Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status500InternalServerError);
        harness.Store.Events.Values.Should().ContainSingle(e =>
            e.StripeEventId == "evt_retry_sink"
            && e.Status == CommerceWebhookStatuses.Failed);
    }

    [Fact]
    public async Task Account_updated_populates_platform_account_id_distinct_from_connected_account()
    {
        var harness = new Harness();
        harness.Stripe.Diagnostics[ConnectedAccount] = new CommercePlatformAccountDiagnostics(
            Id: ConnectedAccount,
            Country: "US",
            ChargesEnabled: false,
            PayoutsEnabled: true,
            DetailsSubmitted: true,
            Capabilities: new Dictionary<string, string> { ["transfers"] = "active" },
            ControllerType: "application",
            DisabledReason: null,
            CurrentlyDue: [],
            Livemode: null);
        var body = AccountUpdatedBody("evt_acct_upd", ConnectedAccount, livemode: false);

        var result = await harness.CreateController(body, Sign(body, CurrentSecret)).Connect("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        harness.Sink.Received.Should().ContainSingle(e =>
            e.EventId == "evt_acct_upd"
            && e.PlatformAccountId == PlatformAccount
            && e.StripeAccountId == ConnectedAccount
            && e.ConnectedAccountId == ConnectedAccount);
    }

    [Fact]
    public async Task Invalid_signature_reports_failure_to_breaker_without_opening_circuit()
    {
        var harness = new Harness { SignatureBurstThreshold = 1 };
        var body = CheckoutCompletedBody("evt_bad_sig_breaker", "cs_test_1", "pi_test_1", livemode: false);
        var controller = harness.CreateController(body, Sign(body, "whsec_wrong_secret"));

        var result = await controller.Account("test", CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        harness.Breaker!.SignatureBurstAlerts.Should().Be(1);
        harness.Breaker.IsOpen("test").Should().BeFalse();
    }

    private static int StatusOf(IActionResult result) =>
        result.Should().BeOfType<ObjectResult>().Subject.StatusCode!.Value;

    private static string Sign(string rawBody, string secret)
    {
        var ts = FixedNow.ToUnixTimeSeconds();
        var sig = StripeWebhookSignature.ComputeSignature(rawBody, ts, secret);
        return $"t={ts},v1={sig}";
    }

    private static CommerceCheckoutSessionResult MakeSession(
        string id,
        string paymentIntentId,
        bool livemode,
        long amountTotalMinor = 1999,
        IReadOnlyDictionary<string, string>? metadata = null) =>
        new(
            Id: id,
            Url: null,
            PaymentIntentId: paymentIntentId,
            Status: "complete",
            PaymentStatus: "paid",
            AmountTotalMinor: amountTotalMinor,
            Currency: "usd",
            CustomerEmail: "buyer@example.com",
            Livemode: livemode,
            ClientReferenceId: "order_1",
            Metadata: metadata ?? new Dictionary<string, string>());

    [Fact]
    public async Task Unit_rail_ignored_event_forwards_to_commerce_and_returns_200_when_processed()
    {
        var harness = new Harness();
        harness.Store.OwnedSessions.Add("cs_test_reuse_01");
        harness.Stripe.Sessions["cs_test_reuse_01"] = MakeSession("cs_test_reuse_01", "pi_test_reuse_01", livemode: false);
        var body = CheckoutCompletedBody("evt_reuse_01", "cs_test_reuse_01", "pi_test_reuse_01", livemode: false);

        var controller = harness.CreateFiatWebhookController(body, Sign(body, CurrentSecret), admitted: true, existingStatus: FiatEventStatuses.Received);
        var result = await controller.Stripe(CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status200OK);
        harness.Sink.Received.Should().ContainSingle(e => e.EventId == "evt_reuse_01");
    }

    [Fact]
    public async Task Unit_rail_ignored_redelivery_retries_commerce_and_returns_500_on_retryable_error()
    {
        var harness = new Harness();
        harness.Store.OwnedSessions.Add("cs_test_reuse_02");
        harness.Stripe.Sessions["cs_test_reuse_02"] = MakeSession("cs_test_reuse_02", "pi_test_reuse_02", livemode: false);
        harness.Sink.NextResult = CommerceWebhookHandleResult.Retry("transient");
        var body = CheckoutCompletedBody("evt_reuse_02", "cs_test_reuse_02", "pi_test_reuse_02", livemode: false);

        var controller = harness.CreateFiatWebhookController(body, Sign(body, CurrentSecret), admitted: false, existingStatus: FiatEventStatuses.Ignored);
        var result = await controller.Stripe(CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        harness.Sink.Received.Should().ContainSingle(e => e.EventId == "evt_reuse_02");
    }

    [Fact]
    public async Task Unit_rail_applied_event_does_not_forward_to_commerce()
    {
        var harness = new Harness();
        var body = CheckoutCompletedBody("evt_unit_applied", "cs_unit_01", "pi_unit_01", livemode: false);

        var controller = harness.CreateFiatWebhookController(body, Sign(body, CurrentSecret), admitted: false, existingStatus: FiatEventStatuses.Applied);
        var result = await controller.Stripe(CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status200OK);
        harness.Sink.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Unconfigured_commerce_secrets_fall_back_to_202_on_unit_rail_webhook()
    {
        var harness = new Harness { Secrets = [] };
        var body = CheckoutCompletedBody("evt_reuse_nosecret", "cs_test_reuse_03", "pi_test_reuse_03", livemode: false);

        var controller = harness.CreateFiatWebhookController(body, Sign(body, CurrentSecret), admitted: true, existingStatus: FiatEventStatuses.Received);
        var result = await controller.Stripe(CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        harness.Sink.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task Subscription_and_invoice_events_pass_when_owned_and_quarantine_when_foreign()
    {
        var harness = new Harness();
        harness.Ownership.OwnedSubscriptions.Add("sub_owned_1");
        var svc = harness.CreateService();

        var ownedSubBody = "{\"id\":\"evt_sub_ok\",\"type\":\"customer.subscription.updated\",\"livemode\":false,\"data\":{\"object\":{\"id\":\"sub_owned_1\",\"object\":\"subscription\"}}}";
        var ownedSubOutcome = await svc.HandleAsync("test", CommerceBrokerEndpoint.Account, ownedSubBody, Sign(ownedSubBody, CurrentSecret));
        ownedSubOutcome.Disposition.Should().Be(CommerceWebhookDisposition.Processed);

        var ownedInvBody = "{\"id\":\"evt_inv_ok\",\"type\":\"invoice.paid\",\"livemode\":false,\"data\":{\"object\":{\"id\":\"in_1\",\"object\":\"invoice\",\"parent\":{\"subscription_details\":{\"subscription\":\"sub_owned_1\"}}}}}";
        var ownedInvOutcome = await svc.HandleAsync("test", CommerceBrokerEndpoint.Account, ownedInvBody, Sign(ownedInvBody, CurrentSecret));
        ownedInvOutcome.Disposition.Should().Be(CommerceWebhookDisposition.Processed);

        var foreignSubBody = "{\"id\":\"evt_sub_bad\",\"type\":\"customer.subscription.deleted\",\"livemode\":false,\"data\":{\"object\":{\"id\":\"sub_foreign_1\",\"object\":\"subscription\"}}}";
        var foreignSubOutcome = await svc.HandleAsync("test", CommerceBrokerEndpoint.Account, foreignSubBody, Sign(foreignSubBody, CurrentSecret));
        foreignSubOutcome.Disposition.Should().Be(CommerceWebhookDisposition.QuarantinedForeign);

        harness.Sink.Received.Select(e => e.EventId).Should().Equal("evt_sub_ok", "evt_inv_ok");
    }

    private static string CheckoutCompletedBody(string eventId, string sessionId, string paymentIntentId, bool livemode, string? account = null)
    {
        var acctProp = account is null ? string.Empty : $"\"account\":\"{account}\",";
        return $"{{\"id\":\"{eventId}\",\"type\":\"checkout.session.completed\",{acctProp}\"livemode\":{(livemode ? "true" : "false")},\"data\":{{\"object\":{{\"id\":\"{sessionId}\",\"object\":\"checkout.session\",\"payment_intent\":\"{paymentIntentId}\",\"amount_total\":999999,\"metadata\":{{\"azoa_rail\":\"goods\"}}}}}}}}";
    }

    private static string ChargeRefundedBody(string eventId, string chargeId, string paymentIntentId, bool livemode) =>
        $"{{\"id\":\"{eventId}\",\"type\":\"charge.refunded\",\"livemode\":{(livemode ? "true" : "false")},\"data\":{{\"object\":{{\"id\":\"{chargeId}\",\"object\":\"charge\",\"payment_intent\":\"{paymentIntentId}\",\"metadata\":{{\"azoa_rail\":\"goods\"}}}}}}}}";

    private static string AccountUpdatedBody(string eventId, string connectedAccountId, bool livemode) =>
        $"{{\"id\":\"{eventId}\",\"type\":\"account.updated\",\"account\":\"{connectedAccountId}\",\"livemode\":{(livemode ? "true" : "false")},\"data\":{{\"object\":{{\"id\":\"{connectedAccountId}\",\"object\":\"account\"}}}}}}";

    private sealed class Harness
    {
        public IReadOnlyList<string> Secrets { get; set; } = [CurrentSecret];
        public InMemoryWebhookStore Store { get; } = new();
        public FakeStripeClient Stripe { get; } = new();
        public FakeOwnership Ownership { get; } = new();
        public FakeSink Sink { get; } = new();
        public List<StripeForeignObject> ForeignRecorded { get; } = [];
        public int SignatureBurstThreshold { get; set; } = 20;
        public CommerceNodeKeyBreaker? Breaker { get; private set; }

        public CommerceWebhookService CreateService()
        {
            var resolver = new FakeResolver(this);
            var monitor = new Mock<IOptionsMonitor<CommerceStripeNodeOptions>>();
            monitor.Setup(m => m.CurrentValue).Returns(new CommerceStripeNodeOptions { SignatureBurstThreshold = SignatureBurstThreshold });
            var cfg = new CommerceStripeConfiguration(monitor.Object, NullLogger<CommerceStripeConfiguration>.Instance, new CommerceStripeTestOverrides());
            var probe = new Mock<ICommerceStripeAccountProbe>();
            probe.Setup(p => p.AccountOfAsync(It.IsAny<StripeCredentials>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CommerceAccountProbeResult(CommerceAccountProbeOutcome.Account, PlatformAccount));
            Breaker = new CommerceNodeKeyBreaker(cfg, probe.Object, new FixedTimeProvider(FixedNow), NullLogger<CommerceNodeKeyBreaker>.Instance);

            var executor = new Mock<ISurrealExecutor>();
            executor
                .Setup(e => e.QueryAsync<StripeForeignObject>(It.IsAny<SurrealQuery>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    var row = new StripeForeignObject { Count = ForeignRecorded.Count + 1 };
                    ForeignRecorded.Add(row);
                    return (IReadOnlyList<StripeForeignObject>)[row];
                });

            var recorder = new CommerceForeignObjectRecorder(executor.Object);
            return new CommerceWebhookService(
                resolver,
                Stripe,
                Ownership,
                Store,
                recorder,
                [Sink],
                NullLogger<CommerceWebhookService>.Instance,
                new FixedTimeProvider(FixedNow),
                Breaker);
        }

        public CommerceWebhookController CreateController(string rawBody, string signatureHeader)
        {
            var service = CreateService();
            var controller = new CommerceWebhookController(service, NullLogger<CommerceWebhookController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        Request =
                        {
                            Body = new MemoryStream(Encoding.UTF8.GetBytes(rawBody)),
                        },
                    },
                },
            };
            controller.Request.Headers[StripeWebhookSignature.HeaderName] = signatureHeader;
            return controller;
        }

        public StripeWebhookController CreateFiatWebhookController(
            string rawBody, string signatureHeader, bool admitted, string existingStatus)
        {
            var options = new FiatOptions
            {
                Enabled = true,
                Environment = "Test",
                Test = { IsEnabled = true, WebhookSecret = CurrentSecret },
            };
            var row = new FiatEvent
            {
                Id = "fiat_event:test",
                ProviderEventId = "evt_test",
                EventType = "checkout.session.completed",
                Status = existingStatus,
                Environment = "Test",
            };
            var inbox = new Mock<IStripeWebhookInbox>();
            inbox
                .Setup(i => i.AdmitAsync(It.IsAny<FiatEvent>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(AZOAResult<FiatEventAdmission>.Success(new FiatEventAdmission(row, admitted)));
            inbox
                .Setup(i => i.RecordOutcomeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string status, string? _, CancellationToken _) =>
                {
                    row.Status = status;
                    return AZOAResult<FiatEvent>.Success(row);
                });

            var controller = new StripeWebhookController(
                options,
                inbox.Object,
                [],
                NullLogger<StripeWebhookController>.Instance,
                new FixedTimeProvider(FixedNow),
                CreateService())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        Request =
                        {
                            Body = new MemoryStream(Encoding.UTF8.GetBytes(rawBody)),
                        },
                    },
                },
            };
            controller.Request.Headers[StripeWebhookSignature.HeaderName] = signatureHeader;
            return controller;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeResolver(Harness harness) : ICommerceCredentialResolver
    {
        public IReadOnlyList<string> BrokerWebhookSecrets(string environment, CommerceBrokerEndpoint endpoint) => harness.Secrets;

        public Task<CommerceCredentialResolution> ResolveNodeAsync(string environment, CommerceNodeCommand command, CancellationToken ct = default)
        {
            var monitor = new Mock<IOptionsMonitor<CommerceStripeNodeOptions>>();
            monitor.Setup(m => m.CurrentValue).Returns(new CommerceStripeNodeOptions());
            var cfg = new CommerceStripeConfiguration(monitor.Object, NullLogger<CommerceStripeConfiguration>.Instance, new CommerceStripeTestOverrides());
            var probe = new Mock<ICommerceStripeAccountProbe>();
            probe.Setup(p => p.AccountOfAsync(It.IsAny<StripeCredentials>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CommerceAccountProbeResult(CommerceAccountProbeOutcome.Account, PlatformAccount));
            var breaker = new CommerceNodeKeyBreaker(cfg, probe.Object, TimeProvider.System, NullLogger<CommerceNodeKeyBreaker>.Instance);
            var cache = new CommerceAccountCheckCache(cfg, TimeProvider.System);
            var creds = new StripeCredentials("https://api.stripe.com", "rk_test_fake", TimeSpan.FromSeconds(5));
            var ctx = new CommerceStripeContext(
                CommerceStripeContext.NodeBindingId, CommerceModes.Broker, PlatformAccount, environment, creds,
                CommerceCredentialPurpose.Node, null, null, breaker, cache);
            return Task.FromResult(CommerceCredentialResolution.Of(ctx));
        }

        public Task<CommerceCredentialResolution> ResolveForNewWorkAsync(string subProductId, string environment, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCredentialResolution> ResolveForRowAsync(CommerceBindingRow row, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCredentialResolution> ResolveForTailAsync(CommerceBindingRow tail, CommerceParentRow parent, CommerceTailKind kind, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class InMemoryWebhookStore : ICommerceWebhookStore
    {
        public Dictionary<string, CommerceWebhookEvent> Events { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OwnedSessions { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OwnedIntents { get; } = new(StringComparer.Ordinal);

        public Task<AZOAResult<CommerceWebhookAdmission>> AdmitAsync(CommerceWebhookEvent candidate, CancellationToken ct = default)
        {
            var id = string.IsNullOrWhiteSpace(candidate.Id)
                ? SurrealCommerceWebhookStore.RecordIdFor(candidate.Environment, candidate.StripeAccountId, candidate.StripeEventId)
                : candidate.Id;
            if (Events.TryGetValue(id, out var existing))
                return Task.FromResult(AZOAResult<CommerceWebhookAdmission>.Success(new(existing, false)));

            candidate.Id = id;
            Events[id] = candidate;
            return Task.FromResult(AZOAResult<CommerceWebhookAdmission>.Success(new(candidate, true)));
        }

        public Task<AZOAResult<CommerceWebhookEvent>> UpdateStatusAsync(string recordId, string status, CancellationToken ct = default)
        {
            if (!Events.TryGetValue(recordId, out var existing))
                return Task.FromResult(AZOAResult<CommerceWebhookEvent>.Failure("Not found."));
            existing.Status = status;
            return Task.FromResult(AZOAResult<CommerceWebhookEvent>.Success(existing));
        }

        public Task<AZOAResult<bool>> OwnsCheckoutSessionAsync(
            string environment, string stripeAccountId, string checkoutSessionId, string? paymentIntentId, CancellationToken ct = default)
        {
            var owned = OwnedSessions.Contains(checkoutSessionId)
                || (!string.IsNullOrWhiteSpace(paymentIntentId) && OwnedIntents.Contains(paymentIntentId));
            return Task.FromResult(AZOAResult<bool>.Success(owned));
        }
    }

    private sealed class FakeOwnership : IStripeObjectOwnership, ICommerceSubscriptionOwnership
    {
        public HashSet<string> OwnedIntents { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OwnedSubscriptions { get; } = new(StringComparer.Ordinal);

        public Task<AZOAResult<bool>> IsGoodsOwnedAsync(
            string environment, string? stripeAccountId, string? paymentIntentId, CancellationToken ct = default) =>
            Task.FromResult(AZOAResult<bool>.Success(!string.IsNullOrWhiteSpace(paymentIntentId) && OwnedIntents.Contains(paymentIntentId)));

        public Task<AZOAResult<bool>> IsSubscriptionOwnedAsync(
            string environment, string? stripeAccountId, string? stripeSubscriptionId, CancellationToken ct = default) =>
            Task.FromResult(AZOAResult<bool>.Success(!string.IsNullOrWhiteSpace(stripeSubscriptionId) && OwnedSubscriptions.Contains(stripeSubscriptionId)));

        public Task<AZOAResult<bool>> IsSubscriptionSessionOwnedAsync(
            string environment, string? stripeAccountId, string? checkoutSessionId, CancellationToken ct = default) =>
            Task.FromResult(AZOAResult<bool>.Success(false));
    }

    private sealed class FakeSink : ICommerceWebhookEventSink
    {
        public List<VerifiedCommerceWebhookEvent> Received { get; } = [];
        public CommerceWebhookHandleResult NextResult { get; set; } = CommerceWebhookHandleResult.Ok;

        public bool Handles(string eventType) => true;

        public Task<CommerceWebhookHandleResult> HandleAsync(VerifiedCommerceWebhookEvent evt, CancellationToken ct)
        {
            Received.Add(evt);
            return Task.FromResult(NextResult);
        }
    }

    private sealed class FakeStripeClient : ICommerceStripeClient
    {
        public Dictionary<string, CommerceCheckoutSessionResult> Sessions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, CommercePaymentIntentResult> Intents { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, CommercePlatformAccountDiagnostics> Diagnostics { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = [];

        public Task<CommerceCallResult<CommerceCheckoutSessionResult>> GetCheckoutSessionAsync(
            CommerceStripeContext context, string sessionId, CancellationToken ct = default)
        {
            Calls.Add($"GetCheckoutSession:{sessionId}");
            return Task.FromResult(Sessions.TryGetValue(sessionId, out var session)
                ? CommerceCallResult<CommerceCheckoutSessionResult>.FromOutcome(StripeCommerceOutcome<CommerceCheckoutSessionResult>.Success(session))
                : CommerceCallResult<CommerceCheckoutSessionResult>.FromOutcome(
                    StripeCommerceOutcome<CommerceCheckoutSessionResult>.Refused(StripeRefusalReason.NotFound, new("not_found", "none", "none", "none"))));
        }

        public Task<CommerceCallResult<CommercePaymentIntentResult>> GetPaymentIntentAsync(
            CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default)
        {
            Calls.Add($"GetPaymentIntent:{paymentIntentId}");
            return Task.FromResult(Intents.TryGetValue(paymentIntentId, out var pi)
                ? CommerceCallResult<CommercePaymentIntentResult>.FromOutcome(StripeCommerceOutcome<CommercePaymentIntentResult>.Success(pi))
                : CommerceCallResult<CommercePaymentIntentResult>.FromOutcome(
                    StripeCommerceOutcome<CommercePaymentIntentResult>.Refused(StripeRefusalReason.NotFound, new("not_found", "none", "none", "none"))));
        }

        public Task<CommerceCallResult<StripeConnectedAccount>> CreateConnectedAccountAsync(CommerceStripeContext context, CommerceAccountRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<StripeConnectedAccount>> GetConnectedAccountAsync(CommerceStripeContext context, string accountId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetConnectedAccountDiagnosticsAsync(CommerceStripeContext context, string accountId, CancellationToken ct = default)
        {
            Calls.Add($"GetConnectedAccountDiagnostics:{accountId}");
            return Task.FromResult(Diagnostics.TryGetValue(accountId, out var diag)
                ? CommerceCallResult<CommercePlatformAccountDiagnostics>.FromOutcome(StripeCommerceOutcome<CommercePlatformAccountDiagnostics>.Success(diag, 200, diag.Id))
                : CommerceCallResult<CommercePlatformAccountDiagnostics>.FromOutcome(
                    StripeCommerceOutcome<CommercePlatformAccountDiagnostics>.Refused(StripeRefusalReason.NotFound, new("not_found", "none", "none", "none"))));
        }

        public Task<CommerceCallResult<StripeAccountLink>> CreateAccountLinkAsync(CommerceStripeContext context, string accountId, string refreshUrl, string returnUrl, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceCheckoutSessionResult>> CreateCheckoutSessionAsync(CommerceStripeContext context, CommerceCheckoutSessionRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<StripeTransfer>> CreateTransferAsync(CommerceStripeContext context, CommerceTransferRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<StripeTransfer>> GetTransferAsync(CommerceStripeContext context, string transferId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<StripeTransferList>> ListTransfersByGroupAsync(CommerceStripeContext context, string transferGroup, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<StripeTransferReversal>> ReverseTransferAsync(CommerceStripeContext context, CommerceReversalRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceRefundResult>> CreateRefundAsync(CommerceStripeContext context, CommerceRefundRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceRefundList>> ListRefundsByPaymentIntentAsync(CommerceStripeContext context, string paymentIntentId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceStripeBalance>> GetBalanceAsync(CommerceStripeContext context, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommercePlatformAccountDiagnostics>> GetPlatformAccountAsync(CommerceStripeContext context, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceCustomerResult>> CreateCustomerAsync(CommerceStripeContext context, CommerceCustomerRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceSubscriptionCheckoutSessionResult>> CreateSubscriptionCheckoutSessionAsync(CommerceStripeContext context, CommerceSubscriptionCheckoutSessionRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceSubscriptionResult>> GetSubscriptionAsync(CommerceStripeContext context, string subscriptionId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceSubscriptionResult>> CancelSubscriptionAsync(CommerceStripeContext context, CommerceCancelSubscriptionRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommercePriceResult>> CreateRecurringPriceAsync(CommerceStripeContext context, CommerceCreateRecurringPriceRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceSubscriptionResult>> UpdateSubscriptionPriceAsync(CommerceStripeContext context, CommerceUpdateSubscriptionPriceRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceBillingPortalSessionResult>> CreateBillingPortalSessionAsync(CommerceStripeContext context, CommerceBillingPortalSessionRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CreateHoldPaymentIntentAsync(CommerceStripeContext context, CommerceCreateHoldPaymentIntentRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CapturePaymentIntentAsync(CommerceStripeContext context, CommerceCapturePaymentIntentRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<CommerceCallResult<CommerceHoldPaymentIntentResult>> CancelPaymentIntentAsync(CommerceStripeContext context, CommerceCancelPaymentIntentRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
