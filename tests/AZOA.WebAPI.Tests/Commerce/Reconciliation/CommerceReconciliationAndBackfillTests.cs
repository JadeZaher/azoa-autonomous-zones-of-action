// SPDX-License-Identifier: UNLICENSED

using System.Security.Cryptography;
using System.Text;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Holons;
using AZOA.WebAPI.Services.Commerce.Payouts;
using AZOA.WebAPI.Services.Commerce.Reconciliation;
using AZOA.WebAPI.Services.Notifications;
using AZOA.WebAPI.Tests.Commerce.Money;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace AZOA.WebAPI.Tests.Commerce.Reconciliation;

public sealed class CommerceReconciliationAndBackfillTests
{
    private const string Env = "test";
    private const string BrokerAccount = "acct_broker_recon";
    private const string SubProductId = "sp_recon";
    private const string BindingKey = "bind_recon_1";
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 15, 0, 0, TimeSpan.Zero);

    // ── CommerceReconciliationWorker ──────────────────────────────────────────

    [Fact]
    public async Task Reconciliation_worker_expires_old_holds_settles_found_payout_and_alerts_stuck_payout()
    {
        var store = new InMemoryCommerceMoneyStore();
        var canonicalBinding = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, BindingKey);

        await store.TryCreateSubProductAsync(new SubProductState
        {
            Id = SubProductId,
            SubProductId = SubProductId,
            State = "active",
            ActivePolicyVersion = 1,
            Circuit = "closed",
            Version = 0,
            UpdatedAt = Now.AddDays(-10),
        });
        await store.CreateBindingAsync(new CommerceCredentialBinding
        {
            Id = BindingKey,
            SubProductId = SubProductId,
            Environment = Env,
            Mode = CommerceModes.Broker,
            StripeAccountId = BrokerAccount,
            State = "active",
            Version = 0,
            CreatedAt = Now.AddDays(-10),
        });

        // Expired open hold
        await store.TryCreateHoldAsync(new CommerceHold
        {
            Id = "pi_expired_1",
            BrokerId = BrokerAccount,
            SubProductId = SubProductId,
            Environment = Env,
            BindingId = canonicalBinding,
            StripeAccountId = BrokerAccount,
            ExternalReferenceId = "ext_exp_1",
            PaymentIntentId = "pi_expired_1",
            AmountMinor = 4000,
            Currency = "usd",
            Status = "requires_capture",
            Version = 0,
            CreatedAt = Now.AddDays(-8),
            UpdatedAt = Now.AddDays(-8),
            ExpiresAt = Now.AddHours(-2),
        });

        // Stuck sending payout > 10m WITH matching Stripe transfer
        await store.CreatePayoutInstructionAsync(new PayoutInstruction
        {
            Id = "inst_found",
            PartId = "part_1",
            PayeeId = "payee_1",
            SubProductId = SubProductId,
            Environment = Env,
            BindingId = canonicalBinding,
            StripeAccountId = BrokerAccount,
            AmountMinor = 1500,
            CreationToken = "tok_1",
            Status = "sending",
            Version = 0,
            CreatedAt = Now.AddMinutes(-15),
        });

        // Stuck sending payout > 30m WITHOUT matching Stripe transfer
        await store.CreatePayoutInstructionAsync(new PayoutInstruction
        {
            Id = "inst_stuck",
            PartId = "part_1",
            PayeeId = "payee_2",
            SubProductId = SubProductId,
            Environment = Env,
            BindingId = canonicalBinding,
            StripeAccountId = BrokerAccount,
            AmountMinor = 2500,
            CreationToken = "tok_2",
            Status = "sending",
            Version = 0,
            CreatedAt = Now.AddMinutes(-45),
        });

        var resolver = new Mock<ICommerceCredentialResolver>();
        resolver.Setup(r => r.ResolveForRowAsync(It.IsAny<CommerceBindingRow>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCredentialResolution.Of(CreateRowContext()));

        var stripe = new Mock<ICommerceStripeClient>();
        stripe.Setup(s => s.GetPaymentIntentAsync(It.IsAny<CommerceStripeContext>(), "pi_expired_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCallResult<CommercePaymentIntentResult>.FromOutcome(
                StripeCommerceOutcome<CommercePaymentIntentResult>.Success(
                    new CommercePaymentIntentResult("pi_expired_1", 4000, 0, "usd", "requires_capture", null, null, false, new Dictionary<string, string>()))));

        stripe.Setup(s => s.ListTransfersByGroupAsync(It.IsAny<CommerceStripeContext>(), "inst:inst_found", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCallResult<StripeTransferList>.FromOutcome(
                StripeCommerceOutcome<StripeTransferList>.Success(
                    new StripeTransferList([new StripeTransfer { TransferId = "tr_found_1", IntentId = "inst_found", AmountMinorUnits = 1500 }], HasMore: false))));

        stripe.Setup(s => s.ListTransfersByGroupAsync(It.IsAny<CommerceStripeContext>(), "inst:inst_stuck", It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommerceCallResult<StripeTransferList>.FromOutcome(
                StripeCommerceOutcome<StripeTransferList>.Success(
                    new StripeTransferList([], HasMore: false))));

        var callbacks = new List<CommercePartnerCallbackEvent>();
        var alerts = new List<OperatorAlert>();
        var projector = new Mock<ICommerceHolonProjector>();

        var services = new ServiceCollection();
        services.AddSingleton<ICommerceMoneyStore>(store);
        services.AddSingleton(resolver.Object);
        services.AddSingleton(stripe.Object);
        services.AddSingleton(projector.Object);
        services.AddSingleton<ICommercePartnerCallbackDispatcher>(new RecordingCallbackDispatcher(callbacks));
        services.AddSingleton<IOperatorAlertSink>(new RecordingAlertSink(alerts));
        using var provider = services.BuildServiceProvider();

        var worker = new CommerceReconciliationWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<CommerceReconciliationWorker>.Instance,
            new FixedTimeProvider(Now));

        await worker.RunOnceAsync(CancellationToken.None);

        // Hold expired (schema-safe status "canceled" with LastError="expired")
        var hold = await store.GetHoldAsync("pi_expired_1");
        hold!.Status.Should().Be("canceled");
        hold.LastError.Should().Be("expired");
        callbacks.Should().ContainSingle(c => c.EventType == CommerceReconciliationWorker.HoldExpiredCallbackType);
        projector.Verify(p => p.ProjectEscrowHoldAsync(
            It.Is<CommerceEscrowHoldProjection>(h => h.HoldId == "pi_expired_1"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Found payout settled to paid
        var foundInst = (await store.ListAllPayoutInstructionsAsync()).Single(i => i.Id == "inst_found");
        foundInst.Status.Should().Be("paid");
        foundInst.StripeTransferId.Should().Be("tr_found_1");

        // Stuck payout stayed sending and emitted critical alert
        var stuckInst = (await store.ListAllPayoutInstructionsAsync()).Single(i => i.Id == "inst_stuck");
        stuckInst.Status.Should().Be("sending");
        alerts.Should().ContainSingle(a => a.Severity == "critical" && a.Key == $"commerce-payout-stuck:{SubProductId}:inst_stuck");
    }

    // ── CommerceHolonBackfillService ──────────────────────────────────────────

    [Fact]
    public async Task Backfill_projects_hierarchy_deduplicates_brokers_and_continues_after_row_errors()
    {
        var store = new InMemoryCommerceMoneyStore();
        await store.TryCreateSubProductAsync(new SubProductState
        {
            Id = "sp_a",
            SubProductId = "sp_a",
            State = "active",
            ActivePolicyVersion = 1,
            Circuit = "closed",
            UpdatedAt = Now,
        });
        await store.TryCreateSubProductAsync(new SubProductState
        {
            Id = "sp_b",
            SubProductId = "sp_b",
            State = "active",
            ActivePolicyVersion = 1,
            Circuit = "closed",
            UpdatedAt = Now,
        });
        await store.CreateBindingAsync(new CommerceCredentialBinding
        {
            Id = "b_a",
            SubProductId = "sp_a",
            Environment = Env,
            Mode = CommerceModes.Broker,
            StripeAccountId = BrokerAccount,
            State = "active",
            CreatedAt = Now,
        });
        await store.CreateBindingAsync(new CommerceCredentialBinding
        {
            Id = "b_b",
            SubProductId = "sp_b",
            Environment = Env,
            Mode = CommerceModes.Broker,
            StripeAccountId = BrokerAccount,
            State = "draining",
            CreatedAt = Now,
        });
        store.Payees["p_1"] = new CommercePayee
        {
            Id = "p_1",
            SubProductId = "sp_a",
            Environment = Env,
            BindingId = "b_a",
            Subject = "seller_1",
            Kind = "seller",
            Status = "active",
        };
        await store.TryCreateHoldAsync(new CommerceHold
        {
            Id = "pi_h1",
            BrokerId = BrokerAccount,
            SubProductId = "sp_a",
            Environment = Env,
            BindingId = "b_a",
            StripeAccountId = BrokerAccount,
            ExternalReferenceId = "ext_h1",
            PaymentIntentId = "pi_h1",
            AmountMinor = 1000,
            Currency = "usd",
            Status = "captured",
            CreatedAt = Now,
            UpdatedAt = Now,
        });
        await store.TryCreateSubscriptionAsync(new CommerceSubscription
        {
            Id = "sub_1",
            BrokerId = BrokerAccount,
            SubProductId = "sp_b",
            Environment = Env,
            BindingId = "b_b",
            StripeAccountId = BrokerAccount,
            ExternalReferenceId = "ext_s1",
            AmountMinor = 2000,
            Currency = "usd",
            Status = "active",
            CreatedAt = Now,
            UpdatedAt = Now,
        });

        var projector = new Mock<ICommerceHolonProjector>();
        var link = new CommerceHolonLink { Id = "lnk", HolonId = "holon:1" };
        var dummyResult = new CommerceHolonProjectionResult(Guid.NewGuid(), "Commerce", null, link);
        projector.Setup(p => p.ProjectBrokerAsync(It.IsAny<CommerceBrokerProjection>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dummyResult);
        projector.Setup(p => p.ProjectSubProductAsync(It.IsAny<CommerceSubProductProjection>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dummyResult);
        projector.Setup(p => p.ProjectPayeeAsync(It.IsAny<CommercePayeeProjection>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("bad payee row"));
        projector.Setup(p => p.ProjectEscrowHoldAsync(It.IsAny<CommerceEscrowHoldProjection>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dummyResult);
        projector.Setup(p => p.ProjectSubscriptionAsync(It.IsAny<CommerceSubscriptionProjection>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(dummyResult);

        var service = new CommerceHolonBackfillService(store, projector.Object, NullLogger<CommerceHolonBackfillService>.Instance);
        var result = await service.BackfillAsync(environmentFilter: Env, CancellationToken.None);

        result.BrokersProjected.Should().Be(1);
        result.SubProductsProjected.Should().Be(2);
        result.PayeesProjected.Should().Be(0);
        result.HoldsProjected.Should().Be(1);
        result.SubscriptionsProjected.Should().Be(1);
        result.Errors.Should().Be(1);
    }

    // ── HmacPayoutApprovalGate ────────────────────────────────────────────────

    [Fact]
    public void Payout_approval_gate_allows_when_disabled()
    {
        var gate = new HmacPayoutApprovalGate(
            Options.Create(new CommerceMoneyOptions { RequirePayoutStepUpApproval = false }),
            new FixedTimeProvider(Now));

        gate.Validate(SubProductId, Env, null, null, out var reason).Should().BeTrue();
        reason.Should().BeNull();
    }

    [Fact]
    public void Payout_approval_gate_validates_hmac_and_replay_window_when_enabled()
    {
        const string secret = "step_up_test_secret_123";
        var gate = new HmacPayoutApprovalGate(
            Options.Create(new CommerceMoneyOptions
            {
                RequirePayoutStepUpApproval = true,
                PayoutStepUpSecret = secret,
            }),
            new FixedTimeProvider(Now));

        var validTs = Now.ToUnixTimeSeconds().ToString();
        var validSig = ComputeHmac(secret, $"{SubProductId}|{Env}|{validTs}");

        gate.Validate(SubProductId, Env, validSig, validTs, out _).Should().BeTrue();
        gate.Validate(SubProductId, Env, $"sha256={validSig}", validTs, out _).Should().BeTrue();

        // Wrong signature
        gate.Validate(SubProductId, Env, ComputeHmac(secret, "other|test|0"), validTs, out _).Should().BeFalse();

        // Missing headers
        gate.Validate(SubProductId, Env, null, null, out _).Should().BeFalse();

        // Stale timestamp (> 5 minutes)
        var staleTs = Now.AddMinutes(-6).ToUnixTimeSeconds().ToString();
        var staleSig = ComputeHmac(secret, $"{SubProductId}|{Env}|{staleTs}");
        gate.Validate(SubProductId, Env, staleSig, staleTs, out _).Should().BeFalse();

        // Missing secret fail-closed
        var unconfigured = new HmacPayoutApprovalGate(
            Options.Create(new CommerceMoneyOptions { RequirePayoutStepUpApproval = true, PayoutStepUpSecret = null }),
            new FixedTimeProvider(Now));
        unconfigured.Validate(SubProductId, Env, validSig, validTs, out _).Should().BeFalse();
    }

    private static string ComputeHmac(string secret, string payload)
        => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

    private static CommerceStripeContext CreateRowContext()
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
            BindingKey, CommerceModes.Broker, BrokerAccount, Env, creds,
            CommerceCredentialPurpose.Row, null, null, breaker, cache);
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
