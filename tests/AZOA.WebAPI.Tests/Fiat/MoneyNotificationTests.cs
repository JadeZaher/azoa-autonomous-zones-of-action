using System.Collections.Concurrent;
using System.Text.Json;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Models.Idempotency;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Services.Fiat;
using AZOA.WebAPI.Services.Fiat.OffRamp;
using AZOA.WebAPI.Services.Fiat.OnRamp;
using AZOA.WebAPI.Services.Fiat.Reversal;
using AZOA.WebAPI.Services.Notifications;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SurrealForge.Client;
using Xunit;
using UserRecord = AZOA.WebAPI.Persistence.SurrealDb.Models.User;

namespace AZOA.WebAPI.Tests.Fiat;

/// <summary>GL-9: one Web Push + email per money event, never at the cost of the money write.</summary>
public sealed class MoneyNotificationTests
{
    private static readonly Guid Member = Guid.NewGuid();
    private static string MemberLink => SurrealLink.ToLink(UserRecord.SchemaNameConst, Member.ToString("N"))!;

    [Fact]
    public async Task Bank_payout_paid_notifies_once_even_when_the_provider_event_is_replayed()
    {
        var world = new World();
        var fixture = new PayoutFixture(world.Notifier);

        await fixture.ReconcileAsync("paid");
        await fixture.ReconcileAsync("paid"); // webhook replay / reconcile rerun

        fixture.Row.Status.Should().Be(FiatPayoutStatuses.Paid);
        world.Push.Should().ContainSingle().Which.Title.Should().Be("Payout sent");
        world.Mail.Sent.Should().ContainSingle().Which.Kind.Should().Be("money.payout_paid");
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    public async Task Bank_payout_failure_notifies_once(string providerStatus)
    {
        var world = new World();
        var fixture = new PayoutFixture(world.Notifier);

        await fixture.ReconcileAsync(providerStatus);
        await fixture.ReconcileAsync(providerStatus);

        world.Push.Should().ContainSingle().Which.Title.Should().Be("Payout failed");
        world.Mail.Sent.Should().ContainSingle().Which.Kind.Should().Be("money.payout_failed");
    }

    [Fact]
    public async Task A_pending_payout_notifies_nobody()
    {
        var world = new World();
        await new PayoutFixture(world.Notifier).ReconcileAsync("in_transit");
        world.Push.Should().BeEmpty();
        world.Mail.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Notifier_failure_never_fails_or_rolls_back_the_payout_settlement()
    {
        var fixture = new PayoutFixture(new ThrowingNotifier());

        var outcome = await fixture.ReconcileAsync("paid");

        outcome.Should().Be(FiatEventOutcome.Applied);
        fixture.Row.Status.Should().Be(FiatPayoutStatuses.Paid);
        fixture.Row.PaidAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Both_channels_failing_inside_the_real_notifier_still_settles()
    {
        var world = new World { Push = { Throws = true }, Mail = { Throws = true } };
        var fixture = new PayoutFixture(world.Notifier);

        var outcome = await fixture.ReconcileAsync("paid");

        outcome.Should().Be(FiatEventOutcome.Applied);
        fixture.Row.Status.Should().Be(FiatPayoutStatuses.Paid);
    }

    [Fact]
    public async Task Top_up_issued_notifies_once_and_a_resave_or_failed_notifier_changes_nothing()
    {
        var world = new World();
        var inner = new InMemoryLotLedger();
        var ledger = new NotifyingOnRampLotLedger(inner, world.Notifier);
        var lot = new OnRampLot { Id = "lot1", SubjectUserId = MemberLink, FiatMinorUnits = 2500, CurrencyCode = "usd", Status = OnRampLotStatuses.Pending };

        (await ledger.UpdateIfVersionAsync(lot.with_(OnRampLotStatuses.Pending), 0)).IsError.Should().BeFalse();
        world.Push.Should().BeEmpty("a Pending lot is not funds applied");

        (await ledger.UpdateIfVersionAsync(lot.with_(OnRampLotStatuses.Issued), 1)).IsError.Should().BeFalse();
        (await ledger.UpdateIfVersionAsync(lot.with_(OnRampLotStatuses.Issued), 2)).IsError.Should().BeFalse();

        var push = world.Push.Should().ContainSingle().Subject;
        push.Body.Should().Be("Your 25.00 USD top-up was applied to your account.");

        var broken = new NotifyingOnRampLotLedger(new InMemoryLotLedger(), new ThrowingNotifier());
        (await broken.UpdateIfVersionAsync(lot.with_(OnRampLotStatuses.Issued), 0)).IsError.Should().BeFalse();
    }

    [Fact]
    public async Task Clawback_notifies_only_when_units_were_actually_recovered()
    {
        var world = new World();
        var ledger = new NotifyingFiatReversalLedger(new InMemoryReversalLedger(), world.Notifier);
        FiatReversal Row(string status) => new()
        {
            Id = "rev1", SubjectUserId = MemberLink, Kind = FiatReversalKinds.Refund, AmountMinorUnits = 1000, CurrencyCode = "usd", Status = status,
        };

        await ledger.UpdateIfVersionAsync(Row(FiatReversalStatuses.Recovering), 0);
        await ledger.UpdateIfVersionAsync(Row(FiatReversalStatuses.Absorbed), 1);
        world.Push.Should().BeEmpty("nothing was taken from the member while recovering or when the platform absorbed it");

        await ledger.UpdateIfVersionAsync(Row(FiatReversalStatuses.Recovered), 2);
        await ledger.UpdateIfVersionAsync(Row(FiatReversalStatuses.Recovered), 3);

        world.Push.Should().ContainSingle().Which.Body.Should().Contain("refund of 10.00 USD");
        world.Mail.Sent.Should().ContainSingle().Which.Kind.Should().Be("money.clawback_applied");
    }

    [Fact]
    public async Task Email_is_skipped_when_the_member_turned_it_off_but_push_still_goes()
    {
        var world = new World();
        world.Preferences.EmailEnabled = false;
        await new PayoutFixture(world.Notifier).ReconcileAsync("paid");
        world.Push.Should().ContainSingle();
        world.Mail.Sent.Should().BeEmpty();
    }

    // ---------------------------------------------------------------- fakes

    private sealed class World
    {
        public RecordingPush Push { get; } = new();
        public RecordingMail Mail { get; } = new();
        public UserNotificationPreference Preferences { get; } = new() { EmailEnabled = true, WebPushEnabled = true };
        public IMoneyEventNotifier Notifier { get; }

        public World()
        {
            var store = new Mock<INotificationChannelStore>();
            store.Setup(x => x.GetPreferencesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Preferences);
            Notifier = new MoneyEventNotifier(new MemoryIdempotency(), Push, store.Object, Mail, NullLogger<MoneyEventNotifier>.Instance);
        }
    }

    private sealed class RecordingPush : List<WebPushNotificationPayload>, IMemberNotificationFanoutService
    {
        public bool Throws { get; set; }
        public Task<NotificationFanoutResult> SendPushAlertAsync(Guid userId, NotificationAlertCategory category, WebPushNotificationPayload payload, CancellationToken ct = default)
        {
            if (Throws) throw new InvalidOperationException("push down");
            category.Should().Be(NotificationAlertCategory.Money);
            Add(payload);
            return Task.FromResult(new NotificationFanoutResult(1, 1, 0));
        }
    }

    private sealed class RecordingMail : IMoneyMailChannel
    {
        public bool Throws { get; set; }
        public List<(string Kind, string Subject, string Text)> Sent { get; } = [];
        public bool SendsMail => true;
        public Task<bool> TrySendAsync(Guid userId, string kind, string subject, string text, CancellationToken ct)
        {
            if (Throws) throw new InvalidOperationException("mail down");
            Sent.Add((kind, subject, text));
            return Task.FromResult(true);
        }
    }

    private sealed class ThrowingNotifier : IMoneyEventNotifier
    {
        public Task NotifyAsync(MoneyNotification notification, CancellationToken ct = default) => throw new InvalidOperationException("notifier down");
    }

    private sealed class MemoryIdempotency : IIdempotencyStore
    {
        private readonly ConcurrentDictionary<string, IdempotencyRecord> _rows = new();
        public Task<IdempotencyClaim> TryClaimAsync(string key, string operationType, CancellationToken ct)
        {
            var fresh = new IdempotencyRecord { Key = key, OperationType = operationType };
            var won = _rows.TryAdd(key, fresh);
            return Task.FromResult(new IdempotencyClaim(won, _rows[key]));
        }
        public Task CompleteAsync(string key, string resultPayload, CancellationToken ct) => Task.CompletedTask;
        public Task FailAsync(string key, string error, CancellationToken ct) => Task.CompletedTask;
        public Task<IdempotencyRecord?> GetAsync(string key, CancellationToken ct) => Task.FromResult(_rows.GetValueOrDefault(key));
    }

    private sealed class InMemoryLotLedger : IOnRampLotLedger
    {
        public Task<AZOAResult<OnRampLot>> UpdateIfVersionAsync(OnRampLot row, long expectedVersion, CancellationToken ct = default) => Task.FromResult(AZOAResult<OnRampLot>.Success(row));
        public Task<AZOAResult<OnRampLotClaim>> ClaimAsync(OnRampLot candidate, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<OnRampLot?>> GetByIntentAsync(string intentId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListIssuedForUserAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListSoldSinceAsync(DateTimeOffset since, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListNeedingOperatorAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryReversalLedger : IFiatReversalLedger
    {
        public Task<AZOAResult<FiatReversal>> UpdateIfVersionAsync(FiatReversal row, long expectedVersion, CancellationToken ct = default) => Task.FromResult(AZOAResult<FiatReversal>.Success(row));
        public Task<AZOAResult<FiatReversalClaim>> ClaimAsync(FiatReversal candidate, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<FiatReversal?>> GetAsync(string recordId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<FiatReversal>>> ListOpenAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<FiatReversal>>> ListForUserAsync(Guid userId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<bool>> HasActiveFlagAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The real <see cref="BankPayoutProcessor"/> (the path webhook and reconcile worker share) over a decorated in-memory ledger.</summary>
    private sealed class PayoutFixture
    {
        public FiatPayout Row { get; private set; } = new()
        {
            Environment = "test", ChainNetwork = "Devnet", Id = Guid.NewGuid().ToString("N"), ConnectedAccountId = "acct_owner",
            ProviderTransferId = "tr_funded", ProviderPayoutId = "po_bank", AmountMinorUnits = 500, CurrencyCode = "usd",
            QuantityBaseUnits = "50000", Status = FiatPayoutStatuses.BankPending, SubjectUserId = MemberLink,
            BankPayoutStartedAt = DateTimeOffset.UtcNow,
        };
        private string _providerStatus = "pending";
        private readonly BankPayoutProcessor _processor;

        public PayoutFixture(IMoneyEventNotifier notifier)
        {
            var inner = new Mock<IFiatPayoutLedger>(MockBehavior.Strict);
            inner.Setup(x => x.UpdateIfVersionAsync(It.IsAny<FiatPayout>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((FiatPayout candidate, long expected, CancellationToken _) =>
                {
                    if (Row.Version != expected) return AZOAResult<FiatPayout>.Failure("Version conflict.");
                    Row = Clone(candidate);
                    return AZOAResult<FiatPayout>.Success(Clone(Row));
                });
            var gateway = new Mock<IStripeConnectGateway>(MockBehavior.Strict);
            gateway.Setup(x => x.GetBankPayoutAsync(It.IsAny<StripeCredentials>(), "acct_owner", "po_bank", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => AZOAResult<StripeBankPayout>.Success(new()
                    { PayoutId = "po_bank", AmountMinorUnits = 500, Currency = "usd", Status = _providerStatus, IntentId = Row.Id }));
            var options = new FiatOptions();
            _processor = new(options, new NotifyingFiatPayoutLedger(inner.Object, notifier), gateway.Object, NullLogger.Instance, TimeProvider.System);
        }

        public Task<FiatEventOutcome> ReconcileAsync(string providerStatus)
        {
            _providerStatus = providerStatus;
            return _processor.ReconcileAsync(Clone(Row), "acct_owner", "po_bank", default);
        }

        private static FiatPayout Clone(FiatPayout row) => JsonSerializer.Deserialize<FiatPayout>(JsonSerializer.Serialize(row))!;
    }
}

internal static class MoneyNotificationTestExtensions
{
    public static OnRampLot with_(this OnRampLot lot, string status)
    {
        lot.Status = status;
        return lot;
    }
}
