using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Blockchain.Wormhole;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Bridge;
using AZOA.WebAPI.Models.Idempotency;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Services;
using AZOA.WebAPI.Services.Bridge;
using AZOA.WebAPI.Tests.TestSupport;
using AZOA.WebAPI.Core.Blockchain.Bridge;
using Microsoft.Extensions.Logging.Abstractions;

using AZOA.WebAPI.Tests.Fakes;

namespace AZOA.WebAPI.Tests.Services;

/// <summary>
/// Phase C items 10-13: reverse resume / idempotency decision tree.
/// See CrossChainBridgeService.ReverseBridgeAsync for the stale-claim tree.
/// See Services/AGENTS.md §bridge-safety.
/// </summary>
public class BridgeReverseRecoveryTests
{
    private const string SourceRecipient = "source-refund-addr";

    // ═══════════════════════════════════════════════════════════════════════════
    // Item 10: Stale claim + Refunded → success replay, no burn.
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task ReverseBridge_StaleClaimRefunded_ReturnsSuccessReplay_NoBurnCall()
    {
        using var h = new ReverseHarness(staleSeconds: 60);

        var userId = Guid.NewGuid();
        var bridgeId = h.SeedBridge(new BridgeTransactionResult
        {
            Id = $"bridge_{Guid.NewGuid():N}",
            UserId = userId,
            SourceChain = "Solana", TargetChain = "Algorand",
            SourceTokenId = "token1", TargetTokenId = "wrapped-token",
            SourceAddress = "src", TargetAddress = "tgt",
            Amount = 1, Mode = BridgeMode.Trusted,
            // Refunded: already reversed — stale claim still InProgress on this row.
            Status = BridgeStatus.Refunded,
            RedemptionTxHash = "prior-burn-tx",
            CreatedAt = DateTime.UtcNow.AddMinutes(-30),
            CompletedAt = DateTime.UtcNow.AddMinutes(-25),
        });

        // Stale InProgress idempotency claim for the reverse operation.
        var iKey = $"bridge-reverse:{bridgeId}:{SourceRecipient}";
        h.IdempotencyStore.SeedAged(iKey, "bridge-reverse", IdempotencyState.InProgress,
            createdAt: DateTime.UtcNow.AddMinutes(-5)); // stale: 5 min > 60 s

        var result = await h.CreateService().ReverseBridgeAsync(bridgeId, SourceRecipient);

        result.IsError.Should().BeFalse("stale claim + Refunded must replay the prior success");
        result.Result!.Status.Should().Be(BridgeStatus.Refunded);

        // Idempotency must now be settled Completed.
        var record = await h.IdempotencyStore.GetAsync(iKey, default);
        record!.State.Should().Be(IdempotencyState.Completed);

        h.Legs.Target.Verify(leg => leg.BurnWrappedAsync(It.IsAny<BridgeBurnRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Item 11: Stale claim + bridge Completed → resume: BurnWrappedAsync called
    //          once, bridge ends Refunded.
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task ReverseBridge_StaleClaimCompleted_ResumesReversal_BurnCalledOnce_EndsRefunded()
    {
        using var h = new ReverseHarness(staleSeconds: 60);

        var userId = Guid.NewGuid();
        var bridgeId = h.SeedBridge(new BridgeTransactionResult
        {
            Id = $"bridge_{Guid.NewGuid():N}",
            UserId = userId,
            SourceChain = "Solana", TargetChain = "Algorand",
            SourceTokenId = "token1", TargetTokenId = "wrapped-token-resume",
            SourceAddress = "src", TargetAddress = "tgt",
            Amount = 1, Mode = BridgeMode.Trusted,
            // Completed but NOT yet Reversing: the Completed→Reversing transition
            // never happened — crash before that gate.
            Status = BridgeStatus.Completed,
            MintTxHash = "prior-mint-tx",
            CreatedAt = DateTime.UtcNow.AddMinutes(-30),
            CompletedAt = DateTime.UtcNow.AddMinutes(-25),
        });

        var iKey = $"bridge-reverse:{bridgeId}:{SourceRecipient}";
        h.IdempotencyStore.SeedAged(iKey, "bridge-reverse", IdempotencyState.InProgress,
            createdAt: DateTime.UtcNow.AddMinutes(-5)); // stale

        int burnCalls = 0;
        h.Legs.Target
            .Setup(leg => leg.BurnWrappedAsync(
                It.IsAny<BridgeBurnRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (BridgeBurnRequest _, CancellationToken __) =>
            {
                Interlocked.Increment(ref burnCalls);
                await Task.Yield();
                return new AZOAResult<string> { IsError = false, Result = "burn-resume-tx" };
            });

        var result = await h.CreateService().ReverseBridgeAsync(bridgeId, SourceRecipient);

        result.IsError.Should().BeFalse("stale Completed must resume into full reverse flow");
        result.Result!.Status.Should().Be(BridgeStatus.Refunded,
            "Completed→Reversing→Refunded is the expected terminal path");
        burnCalls.Should().Be(1, "exactly one burn call in the resume");

        h.GetBridge(bridgeId).Status.Should().Be(BridgeStatus.Refunded);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Item 12: Stale claim + Reversing → parked error, zero burn calls.
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task ReverseBridge_StaleClaimReversing_ParkedError_ZeroBurnCalls()
    {
        using var h = new ReverseHarness(staleSeconds: 60);

        var userId = Guid.NewGuid();
        var bridgeId = h.SeedBridge(new BridgeTransactionResult
        {
            Id = $"bridge_{Guid.NewGuid():N}",
            UserId = userId,
            SourceChain = "Solana", TargetChain = "Algorand",
            SourceTokenId = "token1", TargetTokenId = "wrapped-token-reversing",
            SourceAddress = "src", TargetAddress = "tgt",
            Amount = 1, Mode = BridgeMode.Trusted,
            // Reversing: burn may or may not have landed — ambiguous.
            Status = BridgeStatus.Reversing,
            CreatedAt = DateTime.UtcNow.AddMinutes(-30),
        });

        var iKey = $"bridge-reverse:{bridgeId}:{SourceRecipient}";
        h.IdempotencyStore.SeedAged(iKey, "bridge-reverse", IdempotencyState.InProgress,
            createdAt: DateTime.UtcNow.AddMinutes(-5)); // stale

        var result = await h.CreateService().ReverseBridgeAsync(bridgeId, SourceRecipient);

        result.IsError.Should().BeTrue("Reversing is an ambiguous crash window — must park for reconciliation");
        result.Message.Should().Contain("reconciliation",
            "message must identify the reconciliation hold");

        // Bridge must NOT advance or have a burn attempted.
        h.GetBridge(bridgeId).Status.Should().Be(BridgeStatus.Reversing,
            "the bridge must NOT be transitioned to Failed when parked for reconciliation");

        h.Legs.Target.Verify(leg => leg.BurnWrappedAsync(It.IsAny<BridgeBurnRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Item 13: Concurrent double-reverse → exactly one burn.
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task ReverseBridge_ConcurrentDoubleReverse_ExactlyOneBurnInvocation()
    {
        using var h = new ReverseHarness(staleSeconds: 300);
        const int concurrency = 10;

        var userId = Guid.NewGuid();
        var bridgeId = h.SeedBridge(new BridgeTransactionResult
        {
            Id = $"bridge_{Guid.NewGuid():N}",
            UserId = userId,
            SourceChain = "Solana", TargetChain = "Algorand",
            SourceTokenId = "token1", TargetTokenId = "wrapped-concurrent",
            SourceAddress = "src", TargetAddress = "tgt",
            Amount = 1, Mode = BridgeMode.Trusted,
            Status = BridgeStatus.Completed,
            MintTxHash = "prior-mint",
            CreatedAt = DateTime.UtcNow.AddMinutes(-30),
            CompletedAt = DateTime.UtcNow.AddMinutes(-25),
        });

        // The burn owner parks INSIDE the burn until every other caller has been refused, so
        // all (concurrency - 1) losers deterministically race the in-flight claim rather than
        // arriving after completion (where they would legitimately get an idempotent replay).
        int burnCalls = 0;
        var burnEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Legs.Target
            .Setup(leg => leg.BurnWrappedAsync(
                It.IsAny<BridgeBurnRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (BridgeBurnRequest _, CancellationToken __) =>
            {
                Interlocked.Increment(ref burnCalls);
                burnEntered.TrySetResult();
                await releaseBurn.Task;
                return new AZOAResult<string> { IsError = false, Result = "burn-once-tx" };
            });

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            return await h.CreateService().ReverseBridgeAsync(bridgeId, SourceRecipient);
        })).ToList();

        gate.SetResult();

        var timeout = TimeSpan.FromSeconds(30);
        await burnEntered.Task.WaitAsync(timeout);
        var pending = tasks.ToList();
        while (pending.Count > 1) // everyone except the burn owner
        {
            var finished = await Task.WhenAny(pending).WaitAsync(timeout);
            pending.Remove(finished);
        }
        burnCalls.Should().Be(1, "only the burn owner may have reached the chain while the burn is in flight");
        releaseBurn.SetResult();
        var results = await Task.WhenAll(tasks).WaitAsync(timeout);

        burnCalls.Should().Be(1, "the Completed→Reversing atomic gate must elect a single burn owner");
        results.Count(r => !r.IsError).Should().Be(1, "exactly the burn owner succeeds");
        results.Count(r => r.IsError).Should().Be(concurrency - 1, "every other caller is refused while the burn is in flight");

        h.GetBridge(bridgeId).Status.Should().Be(BridgeStatus.Refunded);

        results.Where(r => !r.IsError)
               .Select(r => r.Result!.Status)
               .Should().OnlyContain(s => s == BridgeStatus.Refunded);

        // Losers must get a deterministic rejection.
        results.Where(r => r.IsError)
               .Should().OnlyContain(r =>
                   r.Message.Contains("in progress", StringComparison.OrdinalIgnoreCase)
                   || r.Message.Contains("concurrent", StringComparison.OrdinalIgnoreCase)
                   || r.Message.Contains("already", StringComparison.OrdinalIgnoreCase)
                   || r.Message.Contains("reversible", StringComparison.OrdinalIgnoreCase)
                   || r.Message.Contains("Reversing", StringComparison.OrdinalIgnoreCase)
                   || r.Message.Contains("Refunded", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReverseBridge_RepeatAfterCompletion_ReplaysSuccess_NoSecondBurn()
    {
        using var h = new ReverseHarness(staleSeconds: 300);
        var bridgeId = h.SeedBridge(new BridgeTransactionResult
        {
            Id = $"bridge_{Guid.NewGuid():N}",
            UserId = Guid.NewGuid(),
            SourceChain = "Solana", TargetChain = "Algorand",
            SourceTokenId = "token1", TargetTokenId = "wrapped-replay",
            SourceAddress = "src", TargetAddress = "tgt",
            Amount = 1, Mode = BridgeMode.Trusted,
            Status = BridgeStatus.Completed,
            MintTxHash = "prior-mint",
            CreatedAt = DateTime.UtcNow.AddMinutes(-30),
            CompletedAt = DateTime.UtcNow.AddMinutes(-25),
        });

        int burnCalls = 0;
        h.Legs.Target
            .Setup(leg => leg.BurnWrappedAsync(
                It.IsAny<BridgeBurnRequest>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref burnCalls);
                return Task.FromResult(new AZOAResult<string> { IsError = false, Result = "burn-once-tx" });
            });

        var first = await h.CreateService().ReverseBridgeAsync(bridgeId, SourceRecipient);
        var second = await h.CreateService().ReverseBridgeAsync(bridgeId, SourceRecipient);

        first.IsError.Should().BeFalse();
        second.IsError.Should().BeFalse("a repeat after completion is an idempotent replay");
        second.Result!.Status.Should().Be(BridgeStatus.Refunded);
        burnCalls.Should().Be(1);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Internal harness
    // ═══════════════════════════════════════════════════════════════════════════

    private sealed class ReverseHarness : IDisposable
    {
        public readonly FakeBridgeStore BridgeStore = new();
        public readonly FakeIdempotencyStore IdempotencyStore = new();
        public readonly Mock<IBlockchainProvider> ProviderMock = new();
        private readonly Mock<IBlockchainProviderFactory> _factory = new();
        private readonly Mock<IWormholeAdapter> _wormhole = new();
        public readonly BridgeLegMocks Legs;
        private readonly int _staleSeconds;

        public ReverseHarness(int staleSeconds)
        {
            _staleSeconds = staleSeconds;
            Legs = ProviderMock.WithBridgeLegs();
            ProviderMock.Setup(p => p.ChainType).Returns("Solana");
            Legs.Source.Setup(leg => leg.ReleaseAsync(It.IsAny<BridgeReleaseRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AZOAResult<string> { IsError = false, Result = "release-tx" });
            _factory.Setup(f => f.GetProvider(It.IsAny<string>(), It.IsAny<ChainNetwork>()))
                .Returns(ProviderMock.Object);
        }

        public CrossChainBridgeService CreateService() => new(
            _factory.Object,
            new WormholeProtocol(_wormhole.Object, NullLogger<WormholeProtocol>.Instance),
            Options.Create(new WormholeConfig { DefaultMode = BridgeMode.Wormhole }),
            BridgeStore,
            IdempotencyStore,
            Mock.Of<ILogger<CrossChainBridgeService>>(),
            Options.Create(new BridgeOptions { RealValueEnabled = true, StaleClaimTakeoverSeconds = _staleSeconds }),
            new ConfigurationBuilder().Build(),
            new ApprovedRealValueKycGate(),
            wallets: new BridgeOwnerWalletStore());

        /// <summary>Seeds a bridge row and returns its ID.</summary>
        public string SeedBridge(BridgeTransactionResult tx)
        {
            BridgeStore.SeedBridge(tx);
            return tx.Id;
        }

        public BridgeTransactionResult GetBridge(string id)
            => BridgeStore.GetBridgeAsync(id).GetAwaiter().GetResult()
               ?? throw new InvalidOperationException($"Bridge '{id}' not found.");

        public void Dispose() { }
    }
}
