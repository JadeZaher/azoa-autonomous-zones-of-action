using System.Collections.Concurrent;
using System.Text.Json;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Models.Idempotency;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Fiat;
using AZOA.WebAPI.Providers.Stripe;
using AZOA.WebAPI.Services.Fiat;
using AZOA.WebAPI.Services.Fiat.OffRamp;
using AZOA.WebAPI.Services.Fiat.OnRamp;
using AZOA.WebAPI.Services.Fiat.Reversal;
using AZOA.WebAPI.Services.Notifications;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SurrealForge.Client;
using Xunit;
using UserRecord = AZOA.WebAPI.Persistence.SurrealDb.Models.User;

namespace AZOA.WebAPI.Tests.Fiat;

/// <summary>GL-9: one Web Push + email per money TRANSITION, never at the cost of the money write.</summary>
public sealed class MoneyNotificationTests
{
    private static readonly Guid Member = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static string LinkFor(Guid user) => SurrealLink.ToLink(UserRecord.SchemaNameConst, user.ToString("N"))!;

    // ------------------------------------------------------------ payouts

    [Fact]
    public async Task Bank_payout_paid_notifies_once_even_when_the_provider_event_is_replayed()
    {
        var world = new World();
        var fixture = new PayoutFixture(world.Notifier);

        await fixture.ReconcileAsync("paid");
        await fixture.ReconcileAsync("paid"); // webhook replay / reconcile rerun
        await world.DrainAsync();

        fixture.Row.Status.Should().Be(FiatPayoutStatuses.Paid);
        world.Push.Should().ContainSingle().Which.Payload.Title.Should().Be("Payout sent");
        world.Mail.Sent.Should().ContainSingle().Which.Kind.Should().Be("money.payout_paid");
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    [InlineData("in_transit")]
    public async Task A_bank_failure_that_parks_for_an_operator_or_a_pending_payout_notifies_nobody(string providerStatus)
    {
        var world = new World();
        await new PayoutFixture(world.Notifier).ReconcileAsync(providerStatus);
        await world.DrainAsync();
        world.Push.Should().BeEmpty();
        world.Mail.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(FiatPayoutStatuses.Returned)]
    [InlineData(FiatPayoutStatuses.Refused)]
    public async Task Payout_failed_fires_once_per_payout_for_Returned_and_Refused(string failedStatus)
    {
        var world = new World();
        var store = new InMemoryLedger<FiatPayout>();
        var ledger = new NotifyingFiatPayoutLedger(new PayoutLedgerFake(store), world.Notifier);
        store.Seed(new FiatPayout { Id = "p1", SubjectUserId = LinkFor(Member), AmountMinorUnits = 500, CurrencyCode = "usd", Status = FiatPayoutStatuses.UnitsCollected });

        await ledger.UpdateIfVersionAsync(PayoutAs("p1", FiatPayoutStatuses.NeedsOperator), 0);
        await ledger.UpdateIfVersionAsync(PayoutAs("p1", failedStatus), 1);
        await ledger.UpdateIfVersionAsync(PayoutAs("p1", failedStatus), 2);
        await world.DrainAsync();

        world.Push.Should().ContainSingle().Which.Payload.Title.Should().Be("Payout failed");
        world.Mail.Sent.Should().ContainSingle().Which.Kind.Should().Be("money.payout_failed");
    }

    [Fact]
    public async Task Payout_notification_goes_to_the_payout_owner_and_nobody_else()
    {
        var world = new World();
        var store = new InMemoryLedger<FiatPayout>();
        var ledger = new NotifyingFiatPayoutLedger(new PayoutLedgerFake(store), world.Notifier);
        store.Seed(new FiatPayout { Id = "mine", SubjectUserId = LinkFor(Member), Status = FiatPayoutStatuses.BankPending });
        store.Seed(new FiatPayout { Id = "theirs", SubjectUserId = LinkFor(Other), Status = FiatPayoutStatuses.BankPending });

        await ledger.UpdateIfVersionAsync(PayoutAs("theirs", FiatPayoutStatuses.Paid, Other), 0);
        await world.DrainAsync();

        world.Push.Select(sent => sent.User).Should().Equal(Other);
        world.Mail.Sent.Select(sent => sent.User).Should().Equal(Other);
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
    public async Task Both_channels_failing_in_the_sender_still_settles_and_skips_nothing_else()
    {
        var world = new World { Push = { Throws = true }, Mail = { Throws = true } };
        var fixture = new PayoutFixture(world.Notifier);

        var outcome = await fixture.ReconcileAsync("paid");
        await world.DrainAsync();

        outcome.Should().Be(FiatEventOutcome.Applied);
        fixture.Row.Status.Should().Be(FiatPayoutStatuses.Paid);
    }

    // ------------------------------------------------------------ top-up lots

    [Fact]
    public async Task Top_up_notifies_once_when_the_lot_becomes_Issued()
    {
        var world = new World();
        var store = new InMemoryLedger<OnRampLot>();
        var ledger = new NotifyingOnRampLotLedger(new LotLedgerFake(store), world.Notifier);
        store.Seed(Lot(OnRampLotStatuses.Pending));

        await ledger.UpdateIfVersionAsync(Lot(OnRampLotStatuses.Pending), 0);
        await ledger.UpdateIfVersionAsync(Lot(OnRampLotStatuses.Issued), 1);
        await ledger.UpdateIfVersionAsync(Lot(OnRampLotStatuses.Issued), 2);
        await world.DrainAsync();

        world.Push.Should().ContainSingle().Which.Payload.Body.Should().Be("Your 25.00 USD top-up was applied to your account.");
    }

    [Fact]
    public async Task Re_saving_an_already_Issued_lot_that_was_never_notified_sends_nothing()
    {
        // Cash-out reservation and reversal compensation re-save old Issued lots through this same ledger.
        var world = new World();
        var store = new InMemoryLedger<OnRampLot>();
        var ledger = new NotifyingOnRampLotLedger(new LotLedgerFake(store), world.Notifier);
        store.Seed(Lot(OnRampLotStatuses.Issued));

        var consumed = Lot(OnRampLotStatuses.Issued);
        consumed.ConsumedBaseUnits = "100";
        (await ledger.UpdateIfVersionAsync(consumed, 0)).IsError.Should().BeFalse();
        await world.DrainAsync();

        world.Push.Should().BeEmpty();
        world.Mail.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failing_notifier_does_not_change_the_lot_save()
    {
        var store = new InMemoryLedger<OnRampLot>();
        var ledger = new NotifyingOnRampLotLedger(new LotLedgerFake(store), new ThrowingNotifier());
        store.Seed(Lot(OnRampLotStatuses.Pending));
        (await ledger.UpdateIfVersionAsync(Lot(OnRampLotStatuses.Issued), 0)).IsError.Should().BeFalse();
    }

    // ------------------------------------------------------------ clawbacks

    [Theory]
    [InlineData(FiatReversalStatuses.Recovered)]
    [InlineData(FiatReversalStatuses.PartiallyRecovered)]
    public async Task Clawback_notifies_once_per_reversal_when_units_were_recovered(string recoveredStatus)
    {
        var world = new World();
        var store = new InMemoryLedger<FiatReversal>();
        var ledger = new NotifyingFiatReversalLedger(new ReversalLedgerFake(store), world.Notifier);
        store.Seed(Reversal(FiatReversalStatuses.Open));

        await ledger.UpdateIfVersionAsync(Reversal(FiatReversalStatuses.Recovering), 0);
        await ledger.UpdateIfVersionAsync(Reversal(FiatReversalStatuses.Absorbed), 1);
        world.Push.Should().BeEmpty("nothing was taken from the member while recovering or when the platform absorbed it");

        await ledger.UpdateIfVersionAsync(Reversal(recoveredStatus), 2);
        await ledger.UpdateIfVersionAsync(Reversal(recoveredStatus), 3); // re-save of the same recovered row
        await world.DrainAsync();
        world.Push.Should().ContainSingle("the clawback fires on the first recovered status, whichever it is");
        await ledger.UpdateIfVersionAsync(Reversal(FiatReversalStatuses.Recovered), 4); // PartiallyRecovered -> Recovered is not a second clawback
        await world.DrainAsync();

        var sent = world.Push.Should().ContainSingle().Subject;
        sent.Payload.Body.Should().Be("A refund on one of your top-ups was applied, and the matching funds were taken back from your account.");
        world.Mail.Sent.Should().ContainSingle().Which.Kind.Should().Be("money.clawback_applied");
    }

    // ------------------------------------------------------------ sender

    [Fact]
    public async Task Email_is_skipped_when_the_member_turned_it_off_but_push_still_goes()
    {
        var world = new World();
        world.Preferences.EmailEnabled = false;
        await new PayoutFixture(world.Notifier).ReconcileAsync("paid");
        await world.DrainAsync();
        world.Push.Should().ContainSingle();
        world.Mail.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_push_skipped_for_quiet_hours_does_not_stop_the_email()
    {
        var world = new World { Push = { Skipped = true } };
        await new PayoutFixture(world.Notifier).ReconcileAsync("paid");
        await world.DrainAsync();
        world.Push.Should().BeEmpty();
        world.Mail.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task A_full_queue_drops_with_an_Error_and_never_blocks_or_fails_the_money_write()
    {
        var logger = new CapturingLogger<MoneyEventNotifier>();
        var notifier = new MoneyEventNotifier(new MemoryIdempotency(), new MoneyNotificationQueue(capacity: 1), logger);

        await notifier.NotifyAsync(Note("a"));
        await notifier.NotifyAsync(Note("b")).WaitAsync(TimeSpan.FromSeconds(2));

        logger.Errors.Should().ContainSingle().Which.Should().Contain("LOST");
    }

    [Fact]
    public async Task The_dispatcher_sends_on_its_own_token_after_the_request_is_over()
    {
        var world = new World();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMoneyNotificationQueue>(world.Queue);
        services.AddSingleton<IIdempotencyStore>(world.Idempotency);
        services.AddSingleton<IMemberNotificationFanoutService>(world.Push);
        services.AddSingleton(world.Store);
        services.AddSingleton<IMoneyMailChannel>(world.Mail);
        services.AddScoped<MoneyNotificationDelivery>();
        using var provider = services.BuildServiceProvider();
        using var dispatcher = new MoneyNotificationDispatcher(world.Queue, provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<MoneyNotificationDispatcher>.Instance);

        using var request = new CancellationTokenSource();
        await world.Notifier.NotifyAsync(Note("late"), request.Token);
        request.Cancel(); // the request ends before the send
        await dispatcher.StartAsync(CancellationToken.None);
        for (var wait = 0; wait < 100 && world.Push.Count == 0; wait++) await Task.Delay(20);
        await dispatcher.StopAsync(CancellationToken.None);

        world.Push.Should().ContainSingle();
        world.Mail.Sent.Should().ContainSingle();
    }

    // ------------------------------------------------------------ wiring

    [Fact]
    public void The_production_registrations_resolve_the_notifying_decorators()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        foreach (var type in new[]
        {
            typeof(SurrealForge.Client.Query.ISurrealExecutor), typeof(AZOA.WebAPI.Interfaces.Managers.IAllocationManager),
            typeof(AZOA.WebAPI.Services.Reserve.IPlatformTokenGenesis), typeof(IRealValueKycGate),
            typeof(AZOA.WebAPI.Services.Reserve.IPlatformReserve), typeof(AZOA.WebAPI.Interfaces.Stores.IExchangeHoldSourceStore),
            typeof(IIdempotencyStore), typeof(AZOA.WebAPI.Sagas.ISagaCoordinator), typeof(AZOA.WebAPI.Providers.Blockchain.IBlockchainProviderFactory),
            typeof(AZOA.WebAPI.Interfaces.Stores.IWalletStore), typeof(IHttpClientFactory),
            typeof(AZOA.WebAPI.Interfaces.HostedSessions.IHostedSessionStore),
            typeof(AZOA.WebAPI.Interfaces.Stores.IUserStore), typeof(AZOA.WebAPI.Services.Auth.IOutboundEmailSender),
        })
            services.AddScoped(type, _ => CreateMock(type));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<AZOA.WebAPI.Services.Notifications.INotificationChannelStore>(_ => Mock.Of<INotificationChannelStore>());
        services.AddScoped<IMemberNotificationFanoutService>(_ => Mock.Of<IMemberNotificationFanoutService>());
        services.AddScoped<IMoneyMailChannel>(_ => Mock.Of<IMoneyMailChannel>());
        services.AddSingleton<IMoneyNotificationQueue>(_ => new MoneyNotificationQueue());
        services.AddScoped<IMoneyEventNotifier, MoneyEventNotifier>();
        services.AddScoped<IReversalFactSource>(_ => Mock.Of<IReversalFactSource>());

        OnRampRegistration.AddFiatOnRamp(services);
        ReversalRegistration.AddFiatReversalPipeline(services);
        OffRampRegistration.AddFiatOffRamp(services);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<IOnRampLotLedger>().Should().BeOfType<NotifyingOnRampLotLedger>();
        scope.ServiceProvider.GetRequiredService<IFiatReversalLedger>().Should().BeOfType<NotifyingFiatReversalLedger>();
        scope.ServiceProvider.GetRequiredService<IFiatPayoutLedger>().Should().BeOfType<NotifyingFiatPayoutLedger>();
    }

    private static object CreateMock(Type type)
        => ((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(type))!).Object;

    // ------------------------------------------------------------ helpers

    private static MoneyNotification Note(string key) => new(Member, key, "money.test", "t", "b", "/wallet");

    private static FiatPayout PayoutAs(string id, string status, Guid? user = null) => new()
    { Id = id, SubjectUserId = LinkFor(user ?? Member), AmountMinorUnits = 500, CurrencyCode = "usd", Status = status };

    private static OnRampLot Lot(string status) => new()
    { Id = "lot1", IntentId = SurrealLink.ToLink(HostedSession.SchemaNameConst, "intent1")!, SubjectUserId = LinkFor(Member), FiatMinorUnits = 2500, CurrencyCode = "usd", Status = status };

    private static FiatReversal Reversal(string status) => new()
    { Id = "rev1", SubjectUserId = LinkFor(Member), Kind = FiatReversalKinds.Refund, AmountMinorUnits = 1000, CurrencyCode = "usd", Status = status };

    private sealed class World
    {
        public RecordingPush Push { get; } = new();
        public RecordingMail Mail { get; } = new();
        public MemoryIdempotency Idempotency { get; } = new();
        public MoneyNotificationQueue Queue { get; } = new();
        public UserNotificationPreference Preferences { get; } = new() { EmailEnabled = true, WebPushEnabled = true };
        public INotificationChannelStore Store { get; }
        public IMoneyEventNotifier Notifier { get; }

        public World()
        {
            var store = new Mock<INotificationChannelStore>();
            store.Setup(x => x.GetPreferencesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Preferences);
            Store = store.Object;
            Notifier = new MoneyEventNotifier(Idempotency, Queue, NullLogger<MoneyEventNotifier>.Instance);
        }

        /// <summary>Runs what the background dispatcher would, deterministically.</summary>
        public async Task DrainAsync()
        {
            var delivery = new MoneyNotificationDelivery(Idempotency, Push, Store, Mail, NullLogger<MoneyNotificationDelivery>.Instance);
            while (Queue.Reader.TryRead(out var notification)) await delivery.DeliverAsync(notification, default);
        }
    }

    private sealed class RecordingPush : List<(Guid User, WebPushNotificationPayload Payload)>, IMemberNotificationFanoutService
    {
        public bool Throws { get; set; }
        public bool Skipped { get; set; }
        public Task<NotificationFanoutResult> SendPushAlertAsync(Guid userId, NotificationAlertCategory category, WebPushNotificationPayload payload, CancellationToken ct = default)
        {
            if (Throws) throw new InvalidOperationException("push down");
            category.Should().Be(NotificationAlertCategory.Money);
            if (Skipped) return Task.FromResult(new NotificationFanoutResult(0, 0, 0, SkippedDisabledOrQuiet: true));
            Add((userId, payload));
            return Task.FromResult(new NotificationFanoutResult(1, 1, 0));
        }
    }

    private sealed class RecordingMail : IMoneyMailChannel
    {
        public bool Throws { get; set; }
        public List<(Guid User, string Kind, string Subject, string Text)> Sent { get; } = [];
        public bool SendsMail => true;
        public Task<bool> TrySendAsync(Guid userId, string kind, string subject, string text, CancellationToken ct)
        {
            if (Throws) throw new InvalidOperationException("mail down");
            Sent.Add((userId, kind, subject, text));
            return Task.FromResult(true);
        }
    }

    private sealed class ThrowingNotifier : IMoneyEventNotifier
    {
        public Task NotifyAsync(MoneyNotification notification, CancellationToken ct = default) => throw new InvalidOperationException("notifier down");
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error) Errors.Add(formatter(state, exception));
        }
    }

    private sealed class MemoryIdempotency : IIdempotencyStore
    {
        private readonly ConcurrentDictionary<string, IdempotencyRecord> _rows = new();
        public Task<IdempotencyClaim> TryClaimAsync(string key, string operationType, CancellationToken ct)
        {
            var won = _rows.TryAdd(key, new IdempotencyRecord { Key = key, OperationType = operationType });
            return Task.FromResult(new IdempotencyClaim(won, _rows[key]));
        }
        public Task CompleteAsync(string key, string resultPayload, CancellationToken ct) => Task.CompletedTask;
        public Task FailAsync(string key, string error, CancellationToken ct) => Task.CompletedTask;
        public Task<IdempotencyRecord?> GetAsync(string key, CancellationToken ct) => Task.FromResult(_rows.GetValueOrDefault(key));
    }

    /// <summary>Stores clones by Id, the way a real ledger returns the persisted row.</summary>
    private sealed class InMemoryLedger<T> where T : class
    {
        private readonly Dictionary<string, T> _rows = [];
        private static string IdOf(T row) => (string)typeof(T).GetProperty("Id")!.GetValue(row)!;
        private static T Clone(T row) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(row))!;
        public void Seed(T row) => _rows[IdOf(row)] = Clone(row);
        public T? Find(string id) => _rows.TryGetValue(id, out var row) ? Clone(row) : null;
        public AZOAResult<T> Save(T row) { _rows[IdOf(row)] = Clone(row); return AZOAResult<T>.Success(Clone(row)); }
    }

    private sealed class LotLedgerFake(InMemoryLedger<OnRampLot> store) : IOnRampLotLedger
    {
        public Task<AZOAResult<OnRampLot>> UpdateIfVersionAsync(OnRampLot row, long expectedVersion, CancellationToken ct = default) => Task.FromResult(store.Save(row));
        public Task<AZOAResult<OnRampLot?>> GetByIntentAsync(string intentId, CancellationToken ct = default) => Task.FromResult(new AZOAResult<OnRampLot?> { Result = store.Find("lot1") });
        public Task<AZOAResult<OnRampLotClaim>> ClaimAsync(OnRampLot candidate, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListIssuedForUserAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListSoldSinceAsync(DateTimeOffset since, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<OnRampLot>>> ListNeedingOperatorAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class ReversalLedgerFake(InMemoryLedger<FiatReversal> store) : IFiatReversalLedger
    {
        public Task<AZOAResult<FiatReversal>> UpdateIfVersionAsync(FiatReversal row, long expectedVersion, CancellationToken ct = default) => Task.FromResult(store.Save(row));
        public Task<AZOAResult<FiatReversal?>> GetAsync(string recordId, CancellationToken ct = default) => Task.FromResult(new AZOAResult<FiatReversal?> { Result = store.Find(recordId) });
        public Task<AZOAResult<FiatReversalClaim>> ClaimAsync(FiatReversal candidate, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<FiatReversal>>> ListOpenAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<FiatReversal>>> ListForUserAsync(Guid userId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<bool>> HasActiveFlagAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class PayoutLedgerFake(InMemoryLedger<FiatPayout> store) : IFiatPayoutLedger
    {
        public Task<AZOAResult<FiatPayout>> UpdateIfVersionAsync(FiatPayout row, long expectedVersion, CancellationToken ct = default) => Task.FromResult(store.Save(row));
        public Task<AZOAResult<FiatPayout?>> GetAsync(string recordId, CancellationToken ct = default) => Task.FromResult(new AZOAResult<FiatPayout?> { Result = store.Find(recordId) });
        public Task<AZOAResult<FiatPayoutClaim>> ClaimAsync(FiatPayout candidate, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<FiatPayoutKeyResolution>> VoidAsync(FiatPayoutRequestFence candidate, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<FiatPayout?>> GetByTransferAsync(string transferId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<FiatPayout>>> ListForUserAsync(Guid userId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<FiatPayout>>> ListCommittingForUserAsync(Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<AZOAResult<IReadOnlyList<FiatPayout>>> ListBoardAsync(int limit, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The real <see cref="BankPayoutProcessor"/> (the path webhook and reconcile worker share) over a decorated in-memory ledger.</summary>
    private sealed class PayoutFixture
    {
        public FiatPayout Row { get; private set; } = new()
        {
            Environment = "test", ChainNetwork = "Devnet", Id = Guid.NewGuid().ToString("N"), ConnectedAccountId = "acct_owner",
            ProviderTransferId = "tr_funded", ProviderPayoutId = "po_bank", AmountMinorUnits = 500, CurrencyCode = "usd",
            QuantityBaseUnits = "50000", Status = FiatPayoutStatuses.BankPending, SubjectUserId = LinkFor(Member),
            BankPayoutStartedAt = DateTimeOffset.UtcNow,
        };
        private string _providerStatus = "pending";
        private readonly BankPayoutProcessor _processor;

        public PayoutFixture(IMoneyEventNotifier notifier)
        {
            var inner = new Mock<IFiatPayoutLedger>(MockBehavior.Strict);
            inner.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new AZOAResult<FiatPayout?> { Result = Clone(Row) });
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
            _processor = new(new FiatOptions(), new NotifyingFiatPayoutLedger(inner.Object, notifier), gateway.Object, NullLogger.Instance, TimeProvider.System);
        }

        public Task<FiatEventOutcome> ReconcileAsync(string providerStatus)
        {
            _providerStatus = providerStatus;
            return _processor.ReconcileAsync(Clone(Row), "acct_owner", "po_bank", default);
        }

        private static FiatPayout Clone(FiatPayout row) => JsonSerializer.Deserialize<FiatPayout>(JsonSerializer.Serialize(row))!;
    }
}
