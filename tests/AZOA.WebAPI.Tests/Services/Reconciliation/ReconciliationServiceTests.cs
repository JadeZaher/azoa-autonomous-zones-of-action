using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Idempotency;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Core.Blockchain.Wormhole;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Idempotency;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.Reconciliation;
using AZOA.WebAPI.Tests.TestSupport;
using AZOA.WebAPI.Core.Blockchain.Bridge;
using AZOA.WebAPI.Services.Bridge;
using Microsoft.Extensions.Logging.Abstractions;

namespace AZOA.WebAPI.Tests.Services.Reconciliation;

/// <summary>
/// Reconciliation tests: "kill mid-op → recovery converges to chain truth".
/// ReconciliationService only mutates via a conditional transition whose predicate
/// pins the expected current status, then asserts exactly one row changed.
/// <see cref="FakeBridgeStore"/> faithfully implements the same single-winner
/// semantics (lock-guarded predicate check + mutation). The chain is mocked; every
/// test asserts reconciliation NEVER calls any on-chain MUTATING method — it
/// strictly OBSERVES via <c>GetTransactionStatusAsync</c>.
/// </summary>
public class ReconciliationServiceTests
{
    /// <summary>
    /// A crash after the on-chain mint but before the Redeeming→Completed write
    /// leaves a row stuck at Redeeming. Reconciliation observes the confirmed
    /// mint and converges to Completed exactly once; a second pass is a no-op
    /// (the conditional UPDATE finds no Status==Redeeming row).
    /// </summary>
    [Fact]
    public async Task KillMidRedeem_ConvergesToChainTruth_Once_AndIdempotent()
    {
        using var harness = new FakeReconHarness();
        // Stale enough to be reconciled (older than BridgeStaleAfterSeconds=60).
        var bridgeId = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Redeeming;
            b.TargetChain = "Algorand";
            b.MintTxHash = "mint_confirmed";
            b.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        });

        // Chain truth: the mint landed (Algorand 'confirmed' positive signal).
        harness.SetupTxStatus("mint_confirmed", new Dictionary<string, object>
        {
            ["confirmed"] = true,
            ["confirmedRound"] = 12345L
        });

        var svc = harness.CreateService();

        var report = await svc.ReconcileBridgeAsync(CancellationToken.None);

        report.Scanned.Should().Be(1);
        report.Advanced.Should().Be(1, "the chain-confirmed mint advances Redeeming→Completed");
        report.Failed.Should().Be(0);
        report.StuckFlagged.Should().Be(0);
        report.Errors.Should().Be(0);

        var advanced = harness.GetBridge(bridgeId);
        advanced.Status.Should().Be(BridgeStatus.Completed);
        advanced.CompletedAt.Should().NotBeNull();

        var second = await svc.ReconcileBridgeAsync(CancellationToken.None);
        second.Scanned.Should().Be(0, "the converged row is terminal and no longer a candidate");
        second.Advanced.Should().Be(0);
        second.Errors.Should().Be(0);

        var stillCompleted = harness.GetBridge(bridgeId);
        stillCompleted.Status.Should().Be(BridgeStatus.Completed);

        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// An ambiguous chain status (IsError — tx not found / RPC down) never
    /// mutates the row: untouched before the hard-stuck age, and after crossing
    /// it the row is still not mutated but counted StuckFlagged for manual
    /// intervention. Reconciliation never guesses.
    /// </summary>
    [Fact]
    public async Task StuckAndChainSilent_NeverMutated_FlaggedOnlyWhenHardStuck()
    {
        using var harness = new FakeReconHarness();

        // Provider can't say anything: IsError result (not found / RPC down).
        harness.SetupTxStatusError("mint_unknown");

        // (a) Stale (reconcilable) but NOT yet hard-stuck.
        var freshlyStuck = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Redeeming;
            b.TargetChain = "Algorand";
            b.MintTxHash = "mint_unknown";
            // > BridgeStaleAfterSeconds(60) but < BridgeHardStuckAfterSeconds(900).
            b.CreatedAt = DateTime.UtcNow.AddSeconds(-120);
        });

        var svc = harness.CreateService();
        var r1 = await svc.ReconcileBridgeAsync(CancellationToken.None);

        r1.Scanned.Should().Be(1);
        r1.Advanced.Should().Be(0);
        r1.Failed.Should().Be(0);
        r1.StuckFlagged.Should().Be(0, "indeterminate but not yet hard-stuck — leave untouched, don't flag");
        harness.GetBridge(freshlyStuck).Status.Should().Be(BridgeStatus.Redeeming,
            "ambiguous chain status must NEVER mutate the row");

        // (b) Same ambiguity, but now PAST the hard-stuck threshold.
        var hardStuck = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Redeeming;
            b.TargetChain = "Algorand";
            b.MintTxHash = "mint_unknown";
            b.CreatedAt = DateTime.UtcNow.AddSeconds(-5000); // > 900s hard-stuck
        });

        var r2 = await svc.ReconcileBridgeAsync(CancellationToken.None);

        // Both rows are still scanned (freshlyStuck still non-terminal).
        r2.Scanned.Should().Be(2);
        r2.Advanced.Should().Be(0);
        r2.Failed.Should().Be(0);
        r2.StuckFlagged.Should().Be(1, "the hard-stuck row is flagged for MANUAL INTERVENTION");

        harness.GetBridge(hardStuck).Status.Should().Be(BridgeStatus.Redeeming,
            "even hard-stuck + indeterminate is NEVER auto-mutated — only flagged");
        harness.GetBridge(freshlyStuck).Status.Should().Be(BridgeStatus.Redeeming);

        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// An EXPLICIT on-chain negative (Solana success=false — tx on-chain and
    /// reverted) moves the row to Failed via the conditional update. Only an
    /// explicit negative, never an ambiguous one, causes an auto-Fail.
    /// </summary>
    [Fact]
    public async Task OnChainExplicitNegative_MarksFailed_ConditionalUpdateRespected()
    {
        using var harness = new FakeReconHarness();
        var bridgeId = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Redeeming;
            b.TargetChain = "Solana";
            b.RedemptionTxHash = "redeem_reverted";
            b.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        });

        // Solana explicit revert: success=false (the tx is ON-chain and failed).
        harness.SetupTxStatus("redeem_reverted", new Dictionary<string, object>
        {
            ["success"] = false
        });

        var svc = harness.CreateService();
        var report = await svc.ReconcileBridgeAsync(CancellationToken.None);

        report.Scanned.Should().Be(1);
        report.Failed.Should().Be(1);
        report.Advanced.Should().Be(0);
        report.StuckFlagged.Should().Be(0);

        var failed = harness.GetBridge(bridgeId);
        failed.Status.Should().Be(BridgeStatus.Failed);
        failed.ErrorMessage.Should().NotBeNullOrEmpty();
        failed.ErrorMessage.Should().Contain("FAILED on-chain");
        failed.CompletedAt.Should().NotBeNull();

        var second = await svc.ReconcileBridgeAsync(CancellationToken.None);
        second.Scanned.Should().Be(0);
        second.Failed.Should().Be(0);
        harness.GetBridge(bridgeId).Status.Should().Be(BridgeStatus.Failed);

        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// A non-terminal bridge tx younger than BridgeStaleAfterSeconds is ignored
    /// entirely (never scanned, never probed, never written) so reconciliation
    /// does not race a healthy live request still completing.
    /// </summary>
    [Fact]
    public async Task FreshInFlightBridge_NotScanned_NoProviderCall_NoWrite()
    {
        using var harness = new FakeReconHarness();
        var bridgeId = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Redeeming;
            b.TargetChain = "Algorand";
            b.MintTxHash = "mint_in_flight";
            // YOUNGER than BridgeStaleAfterSeconds(60) — a live, healthy request.
            b.CreatedAt = DateTime.UtcNow.AddSeconds(-5);
        });

        // If it were probed this would (wrongly) confirm — it must NOT be probed.
        harness.SetupTxStatus("mint_in_flight", new Dictionary<string, object>
        {
            ["confirmed"] = true
        });

        var svc = harness.CreateService();
        var report = await svc.ReconcileBridgeAsync(CancellationToken.None);

        report.Scanned.Should().Be(0, "rows younger than the stale threshold are not candidates");
        report.Advanced.Should().Be(0);
        report.Failed.Should().Be(0);
        report.StuckFlagged.Should().Be(0);

        harness.GetBridge(bridgeId).Status.Should().Be(BridgeStatus.Redeeming,
            "a fresh in-flight row must be left strictly alone");

        harness.ProviderMock.Verify(p => p.GetTransactionStatusAsync(
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// A stale Pending op whose Parameters["TxHash"] the chain confirms advances
    /// to Completed via the conditional write; an op with no TxHash is flagged
    /// once hard-stuck but never mutated. Ops reconciliation only OBSERVES — it
    /// never re-broadcasts.
    /// </summary>
    [Fact]
    public async Task Operations_ConfirmedAdvances_NoTxHashFlagged_NeverRebroadcast()
    {
        using var harness = new FakeReconHarness();

        // (a) Pending op WITH a confirmed on-chain tx.
        var confirmedOp = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.Pending;
            o.OperationType = "Mint";
            o.CreatedDate = DateTime.UtcNow.AddMinutes(-30);
            o.Parameters = new Dictionary<string, string>
            {
                ["TxHash"] = "op_tx_confirmed",
                ["ChainType"] = "Algorand"
            };
        });
        harness.SetupTxStatus("op_tx_confirmed", new Dictionary<string, object>
        {
            ["confirmed"] = true
        });

        // (b) AwaitingSignature op with NO TxHash, hard-stuck → flag, no mutate.
        var noHashOp = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.AwaitingSignature;
            o.OperationType = "Transfer";
            o.CreatedDate = DateTime.UtcNow.AddSeconds(-5000); // > 900 hard-stuck
            o.Parameters = new Dictionary<string, string>(); // nothing observable
        });

        var svc = harness.CreateService();
        var report = await svc.ReconcileOperationsAsync(CancellationToken.None);

        report.Scanned.Should().Be(2);
        report.Advanced.Should().Be(1, "the chain-confirmed op advances Pending→Completed");
        report.StuckFlagged.Should().Be(1, "the no-TxHash hard-stuck op is flagged, not mutated");
        report.Failed.Should().Be(0);
        report.Errors.Should().Be(0);

        var done = harness.GetOperation(confirmedOp);
        done.Status.Should().Be(OperationStatus.Completed);
        done.CompletedDate.Should().NotBeNull();

        var stillStuck = harness.GetOperation(noHashOp);
        stillStuck.Status.Should().Be(OperationStatus.AwaitingSignature,
            "no observable tx ⇒ NEVER mutate; only flag for manual intervention");
        stillStuck.CompletedDate.Should().BeNull();

        var second = await svc.ReconcileOperationsAsync(CancellationToken.None);
        second.Scanned.Should().Be(1);
        second.Advanced.Should().Be(0);
        second.StuckFlagged.Should().Be(1);
        harness.GetOperation(confirmedOp).Status.Should().Be(OperationStatus.Completed);

        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// Simulated-rail restart: a sim:tx operation written by a previous process reconciles on a FRESH simulated provider
    /// (empty ledger) without a failure or flag, and a live-chain row beside it is reconciled exactly as before.
    /// </summary>
    [Fact]
    public async Task Operations_SimulatedRowsAfterRestart_AdvanceWithoutFailure_LiveRowsUnaffected()
    {
        using var harness = new FakeReconHarness();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var beforeRestart = new AZOA.WebAPI.Providers.Blockchain.Simulated.SimulatedBlockchainProvider(
            config, NullLogger<AZOA.WebAPI.Providers.Blockchain.Simulated.SimulatedBlockchainProvider>.Instance);
        var address = AZOA.WebAPI.Providers.Blockchain.Simulated.SimulatedBlockchainProvider.SimAddress("Simulated", "recon");
        var simHash = (await beforeRestart.MintAsync("zz-unit", 5UL, "Fungible", address)).Result!;
        var afterRestart = new AZOA.WebAPI.Providers.Blockchain.Simulated.SimulatedBlockchainProvider(
            config, NullLogger<AZOA.WebAPI.Providers.Blockchain.Simulated.SimulatedBlockchainProvider>.Instance);
        harness.FactoryMock.Setup(f => f.GetProvider("Simulated", It.IsAny<ChainNetwork>())).Returns(afterRestart);

        var simOp = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.PendingConfirmation;
            o.OperationType = "Mint";
            o.CreatedDate = DateTime.UtcNow.AddHours(-2);
            o.Parameters = new Dictionary<string, string> { ["TxHash"] = simHash, ["ChainType"] = "Simulated" };
        });
        var liveOp = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.PendingConfirmation;
            o.OperationType = "Transfer";
            o.CreatedDate = DateTime.UtcNow.AddMinutes(-30);
            o.Parameters = new Dictionary<string, string> { ["TxHash"] = "live_tx", ["ChainType"] = "Algorand" };
        });
        harness.SetupTxStatus("live_tx", new Dictionary<string, object> { ["confirmed"] = true });

        var report = await harness.CreateService().ReconcileOperationsAsync(CancellationToken.None);

        report.Failed.Should().Be(0);
        report.StuckFlagged.Should().Be(0, "a simulated row is never escalated for manual intervention after a restart");
        report.Advanced.Should().Be(2);
        harness.GetOperation(simOp).Status.Should().Be(OperationStatus.Completed);
        harness.GetOperation(liveOp).Status.Should().Be(OperationStatus.Completed);
    }

    [Fact]
    public async Task Operations_PendingConfirmation_IsSweptAndAdvancedFromChainTruth()
    {
        using var harness = new FakeReconHarness();
        var operationId = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.PendingConfirmation;
            o.OperationType = "Transfer";
            o.CreatedDate = DateTime.UtcNow.AddMinutes(-30);
            o.Parameters = new Dictionary<string, string>
            {
                ["TxHash"] = "pending_confirmation_tx",
                ["ChainType"] = "Algorand",
                ["ChainNetwork"] = "Testnet",
            };
        });
        harness.SetupTxStatus("pending_confirmation_tx", new Dictionary<string, object>
        {
            ["confirmed"] = true,
        });

        var report = await harness.CreateService().ReconcileOperationsAsync(CancellationToken.None);

        report.Scanned.Should().Be(1);
        report.Advanced.Should().Be(1);
        harness.GetOperation(operationId).Status.Should().Be(OperationStatus.Completed);
        harness.FactoryMock.Verify(
            f => f.GetProvider("Algorand", ChainNetwork.Testnet),
            Times.Once);
        harness.AssertNoOnChainMutation();
    }

    [Fact]
    public async Task Operations_DefaultChainWithPersistedTestnet_ResolvesDefaultChainOnTestnet()
    {
        using var harness = new FakeReconHarness();
        var operationId = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.PendingConfirmation;
            o.OperationType = "Transfer";
            o.CreatedDate = DateTime.UtcNow.AddMinutes(-30);
            o.Parameters = new Dictionary<string, string>
            {
                ["TxHash"] = "default_chain_testnet_tx",
                ["ChainNetwork"] = "Testnet",
            };
        });
        harness.SetupTxStatus("default_chain_testnet_tx", new Dictionary<string, object>
        {
            ["confirmed"] = true,
        });

        var report = await harness.CreateService().ReconcileOperationsAsync(CancellationToken.None);

        report.Advanced.Should().Be(1);
        harness.GetOperation(operationId).Status.Should().Be(OperationStatus.Completed);
        harness.FactoryMock.Verify(f => f.GetDefaultProvider(), Times.Once);
        harness.FactoryMock.Verify(
            f => f.GetProvider("Solana", ChainNetwork.Testnet),
            Times.Once);
        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// An orphan lock stuck Initiated/Locked with a LockTxHash: a CONFIRMED
    /// source-chain lock advances the lifecycle flag; an ambiguous hard-stuck
    /// lock is flagged for manual reversal but never mutated and funds never
    /// moved. Recovery is by OBSERVING the source chain only.
    /// </summary>
    [Fact]
    public async Task OrphanLock_ConfirmedAdvances_UnconfirmedFlagged_NeverReverses()
    {
        using var harness = new FakeReconHarness();

        // (a) Initiated with a LockTxHash the SOURCE chain confirms → Locked.
        var confirmedLock = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Initiated;
            b.SourceChain = "Solana";          // probed chain for the lock phase
            b.TargetChain = "Algorand";
            b.LockTxHash = "lock_confirmed";
            b.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        });
        harness.SetupTxStatus("lock_confirmed", new Dictionary<string, object>
        {
            ["success"] = true // Solana positive confirmation
        });

        // (b) Locked, LockTxHash chain can't resolve, hard-stuck → flag, no move.
        var orphanLock = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Locked;
            b.SourceChain = "Solana";
            b.TargetChain = "Algorand";
            b.LockTxHash = "lock_unknown";
            b.CreatedAt = DateTime.UtcNow.AddSeconds(-5000); // hard-stuck
        });
        harness.SetupTxStatusError("lock_unknown");

        var svc = harness.CreateService();
        var report = await svc.ReconcileBridgeAsync(CancellationToken.None);

        report.Scanned.Should().Be(2);
        report.Advanced.Should().Be(1, "a chain-confirmed lock advances Initiated→Locked");
        report.StuckFlagged.Should().Be(1, "an indeterminate hard-stuck lock is flagged for manual reversal");
        report.Failed.Should().Be(0, "reconciliation never auto-fails an ambiguous lock");

        harness.GetBridge(confirmedLock).Status.Should().Be(BridgeStatus.Locked);

        var orphan = harness.GetBridge(orphanLock);
        orphan.Status.Should().Be(BridgeStatus.Locked,
            "an unresolved orphan lock is flagged but NEVER mutated");
        orphan.ErrorMessage.Should().BeNull("flagging is log/report only — no row mutation, funds untouched");

        // Funds never moved: no reversal / burn / lock / transfer on-chain.
        harness.AssertNoOnChainMutation();
    }

    // ─── HIGH-3: orphaned idempotency record settlement ───

    /// <summary>
    /// HIGH-3: a crash AFTER the on-chain mint but BEFORE CompleteAsync leaves
    /// the bridge row Redeeming AND its IdempotencyRecord stuck InProgress
    /// (poisoning every retry forever). Reconciliation observes the confirmed
    /// mint, advances Redeeming→Completed AND settles the orphaned record to
    /// Completed. A second pass is fully idempotent (record already terminal).
    /// </summary>
    [Fact]
    public async Task BridgeConfirmedTerminal_SettlesOrphanedInProgressIdempotency_AndIdempotentOnRerun()
    {
        using var harness = new FakeReconHarness();
        const string idemKey = "bridge-redeem:br_orphan:digestabc";

        // Orphaned InProgress claim left by the dead process.
        harness.SeedIdempotency(idemKey, IdempotencyState.InProgress, "bridge-redeem");

        var bridgeId = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Redeeming;
            b.TargetChain = "Algorand";
            b.RedemptionTxHash = "redeem_confirmed";
            b.IdempotencyKey = idemKey;
            b.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        });
        harness.SetupTxStatus("redeem_confirmed", new Dictionary<string, object>
        {
            ["confirmed"] = true
        });

        var svc = harness.CreateService();
        var report = await svc.ReconcileBridgeAsync(CancellationToken.None);

        report.Advanced.Should().Be(1);
        report.Errors.Should().Be(0);

        harness.GetBridge(bridgeId).Status.Should().Be(BridgeStatus.Completed);

        var settled = harness.GetIdempotency(idemKey);
        settled.Should().NotBeNull();
        settled!.State.Should().Be(IdempotencyState.Completed,
            "the orphaned InProgress claim is settled once chain truth confirms the mint");
        settled.ResultPayload.Should().Be("redeem_confirmed",
            "the confirmed redeem tx hash is cached for idempotent replay");

        // Re-run: the bridge is terminal (not scanned) and the record is
        // already Completed — nothing errors, nothing changes.
        var second = await svc.ReconcileBridgeAsync(CancellationToken.None);
        second.Errors.Should().Be(0);
        harness.GetIdempotency(idemKey)!.State.Should().Be(IdempotencyState.Completed);

        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// HIGH-3 (operation path): a chain-confirmed Pending op whose Parameters
    /// carry an explicit IdempotencyKey settles the orphaned InProgress record
    /// to Completed. (When the key is NOT resolvable the service flags manual
    /// intervention and never fabricates a key — exercised by leaving no key.)
    /// </summary>
    [Fact]
    public async Task OperationConfirmedTerminal_SettlesResolvableIdempotency_LeavesUnresolvableUntouched()
        {
            using var harness = new FakeReconHarness();
            const string idemKey = "op:explicit-key:abc123";
            const string replayPayload = "{\"operationId\":\"fee-bearing-allocation\",\"nodeFeeScheduleVersion\":7}";
            harness.SeedIdempotency(idemKey, IdempotencyState.InProgress, "Mint");

        // (a) op WITH an explicit resolvable key in Parameters.
        var keyedOp = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.Pending;
            o.OperationType = "Mint";
            o.CreatedDate = DateTime.UtcNow.AddMinutes(-30);
            o.Parameters = new Dictionary<string, string>
            {
                ["TxHash"] = "op_confirmed",
                    ["ChainType"] = "Algorand",
                    ["IdempotencyKey"] = idemKey,
                    [IdempotencyParameterNames.ResultPayload] = replayPayload,
                };
        });
        harness.SetupTxStatus("op_confirmed", new Dictionary<string, object>
        {
            ["confirmed"] = true
        });

        // (b) op WITHOUT a resolvable key — must NOT fabricate one; the
        // unrelated seeded record stays InProgress, op still advances.
        var unkeyedOp = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.Pending;
            o.OperationType = "Transfer";
            o.CreatedDate = DateTime.UtcNow.AddMinutes(-30);
            o.Parameters = new Dictionary<string, string>
            {
                ["TxHash"] = "op_confirmed",
                ["ChainType"] = "Algorand",
            };
        });

        var svc = harness.CreateService();
        var report = await svc.ReconcileOperationsAsync(CancellationToken.None);

        report.Advanced.Should().Be(2, "both confirmed ops advance to Completed");
        report.Errors.Should().Be(0);

        harness.GetOperation(keyedOp).Status.Should().Be(OperationStatus.Completed);
        harness.GetOperation(unkeyedOp).Status.Should().Be(OperationStatus.Completed);

            harness.GetIdempotency(idemKey)!.State.Should().Be(IdempotencyState.Completed,
                "the resolvable-key op settles its orphaned InProgress record");
            harness.GetIdempotency(idemKey)!.ResultPayload.Should().Be(replayPayload,
                "the owning allocation replay payload must survive reconciliation");

        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// A receipt poll may arrive after a process persisted a locally-terminal
    /// allocation operation but crashed before completing the outer allocation
    /// claim. The targeted path must re-observe chain truth before settling the
    /// claim; it never trusts the local terminal flag or broadcasts anything.
    /// </summary>
    [Fact]
    public async Task TargetedTerminalOperation_ReobservesChainBeforeSettlingOuterAllocationClaim()
    {
        using var harness = new FakeReconHarness();
        const string outerKey = "alloc:tenant-key:payment-123";
        const string replayPayload = "{\"operationId\":\"receipt-operation\"}";
        harness.SeedIdempotency(outerKey, IdempotencyState.InProgress, "fiat_allocation");

        var operationId = harness.SeedOperation(o =>
        {
            o.Status = OperationStatus.Minted;
            o.OperationType = "Mint";
            o.CreatedDate = DateTime.UtcNow.AddMinutes(-30);
            o.Parameters = new Dictionary<string, string>
            {
                ["TxHash"] = "receipt_confirmed",
                ["ChainType"] = "Algorand",
                ["IdempotencyKey"] = outerKey,
                [IdempotencyParameterNames.ResultPayload] = replayPayload,
            };
        });
        harness.SetupTxStatus("receipt_confirmed", new Dictionary<string, object>
        {
            ["confirmed"] = true,
        });

        var report = await harness.CreateService().ReconcileOperationAsync(
            operationId, CancellationToken.None);

        report.Scanned.Should().Be(1);
        harness.GetOperation(operationId).Status.Should().Be(OperationStatus.Minted,
            "targeted reconciliation does not rewrite an already-terminal operation");
        harness.GetIdempotency(outerKey)!.State.Should().Be(IdempotencyState.Completed,
            "only a positive chain observation may settle the orphaned outer claim");
        harness.GetIdempotency(outerKey)!.ResultPayload.Should().Be(replayPayload);
        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// HIGH-3 idempotency safety: a record that is ALREADY terminal
    /// (Completed/Failed) is left strictly untouched — reconciliation never
    /// re-writes a settled record, and never errors doing the check.
    /// </summary>
    [Fact]
    public async Task AlreadyTerminalIdempotencyRecord_LeftUntouched()
    {
        using var harness = new FakeReconHarness();
        const string idemKey = "bridge-redeem:br_done:digestxyz";

        // Already settled (e.g. the original request DID complete it).
        harness.SeedIdempotency(idemKey, IdempotencyState.Completed, "bridge-redeem");
        var before = harness.GetIdempotency(idemKey)!;
        before.State.Should().Be(IdempotencyState.Completed);
        var beforeUpdatedAt = before.UpdatedAt;

        var bridgeId = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Redeeming;
            b.TargetChain = "Algorand";
            b.RedemptionTxHash = "redeem_confirmed2";
            b.IdempotencyKey = idemKey;
            b.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        });
        harness.SetupTxStatus("redeem_confirmed2", new Dictionary<string, object>
        {
            ["confirmed"] = true
        });

        var svc = harness.CreateService();
        var report = await svc.ReconcileBridgeAsync(CancellationToken.None);

        report.Advanced.Should().Be(1);
        report.Errors.Should().Be(0);
        harness.GetBridge(bridgeId).Status.Should().Be(BridgeStatus.Completed);

        var after = harness.GetIdempotency(idemKey)!;
        after.State.Should().Be(IdempotencyState.Completed,
            "an already-terminal record is never re-written");
        after.UpdatedAt.Should().Be(beforeUpdatedAt,
            "the settled record is skipped (GetAsync-first) — not touched at all");

        harness.AssertNoOnChainMutation();
    }

    // ─── MEDIUM-3: explicit Reversing state — reversal-in-flight not advanced ───

    /// <summary>
    /// MEDIUM-3 (explicit provenance): ReverseBridgeAsync now moves a bridge
    /// Completed→<see cref="BridgeStatus.Reversing"/> (an EXPLICIT state, not
    /// Redeeming) before the on-chain burn. Reconciliation must recognize a
    /// Reversing row as a reversal-in-flight by its state alone — NOT infer it
    /// from a CompletedAt timestamp or a "bridge-reverse" idempotency-key
    /// sniff — and must NOT advance it (advancing would mask the in-flight
    /// refund) nor mutate it: flag for MANUAL INTERVENTION and leave untouched.
    /// </summary>
    [Fact]
    public async Task ReversingState_NotAdvanced_FlaggedForManualIntervention()
    {
        using var harness = new FakeReconHarness();

        // Reverse-in-flight: ReverseBridgeAsync moved it Completed→Reversing.
        // No CompletedAt / idempotency-key inference is needed — the explicit
        // Reversing state IS the provenance.
        var reversingId = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Reversing;
            b.TargetChain = "Algorand";
            b.RedemptionTxHash = "would_confirm_if_probed";
            b.IdempotencyKey = "bridge-reverse:br_x:sourceRecipient";
            b.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        });
        // If the guard failed and this were probed, it would WRONGLY confirm.
        harness.SetupTxStatus("would_confirm_if_probed", new Dictionary<string, object>
        {
            ["confirmed"] = true
        });

        var svc = harness.CreateService();
        var report = await svc.ReconcileBridgeAsync(CancellationToken.None);

        report.Scanned.Should().Be(1,
            "a Reversing row is still swept (NonTerminalBridge includes Reversing)");
        report.Advanced.Should().Be(0,
            "a Reversing row must NEVER be advanced to Completed");
        report.Failed.Should().Be(0);
        report.StuckFlagged.Should().Be(1,
            "reversal-in-flight is flagged for MANUAL INTERVENTION, not mutated");

        var row = harness.GetBridge(reversingId);
        row.Status.Should().Be(BridgeStatus.Reversing,
            "the explicit Reversing state is left untouched (masking it would lose the refund)");

        // It must not even be probed — the explicit-state guard short-circuits
        // before the chain probe.
        harness.ProviderMock.Verify(p => p.GetTransactionStatusAsync(
            It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.AssertNoOnChainMutation();
    }

    /// <summary>
    /// The provenance fix's whole point: a FORWARD redeem in Redeeming is
    /// NEVER mistaken for a reversal anymore. The old heuristic flagged any
    /// Redeeming row whose CompletedAt was set (or whose IdempotencyKey looked
    /// reverse-ish) as reversal-in-flight — a fresh redeem that legitimately
    /// carried a CompletedAt (or a redeem keyed off a string containing
    /// "reverse") would be wrongly frozen. With explicit state, a Redeeming row
    /// is unambiguously a forward redeem: a chain-confirmed redeem advances
    /// Redeeming→Completed exactly as before, regardless of CompletedAt /
    /// IdempotencyKey content.
    /// </summary>
    [Fact]
    public async Task ForwardRedeeming_WithCompletedAtAndReverseishKey_StillAdvances_NotFrozen()
    {
        using var harness = new FakeReconHarness();

        // A genuine forward redeem in Redeeming that ALSO has CompletedAt set
        // and an idempotency key containing "reverse" — the exact inputs the
        // old CompletedAt/key heuristic would have FALSELY frozen as a reversal.
        var redeemId = harness.SeedBridge(b =>
        {
            b.Status = BridgeStatus.Redeeming;
            b.TargetChain = "Algorand";
            b.RedemptionTxHash = "redeem_confirmed_fwd";
            b.IdempotencyKey = "bridge-reverse-lookalike:not-a-reversal";
            b.CompletedAt = DateTime.UtcNow.AddMinutes(-10); // old heuristic trap
            b.CreatedAt = DateTime.UtcNow.AddMinutes(-30);
        });
        harness.SetupTxStatus("redeem_confirmed_fwd", new Dictionary<string, object>
        {
            ["confirmed"] = true
        });

        var svc = harness.CreateService();
        var report = await svc.ReconcileBridgeAsync(CancellationToken.None);

        report.Scanned.Should().Be(1);
        report.Advanced.Should().Be(1,
            "a forward Redeeming redeem is unambiguous now — explicit state, " +
            "no CompletedAt/key inference can freeze it");
        report.StuckFlagged.Should().Be(0,
            "a forward redeem must NOT be flagged as reversal-in-flight");

        harness.GetBridge(redeemId).Status.Should().Be(BridgeStatus.Completed);

        harness.AssertNoOnChainMutation();
    }

    // ─── SQLite harness + Moq chain doubles ───

    /// <summary>
    /// Wraps <see cref="FakeBridgeStore"/> and <see cref="FakeIdempotencyStore"/>
    /// with the reconciliation options and the mocked chain (a single
    /// <see cref="IBlockchainProvider"/> behind a
    /// <see cref="IBlockchainProviderFactory"/> for both <c>GetProvider</c> and
    /// <c>GetDefaultProvider</c>).
    /// </summary>
    private sealed class FakeReconHarness : IDisposable
    {
        private readonly FakeBridgeStore _fakeBridge = new();
        private readonly FakeIdempotencyStore _fakeIdempotency = new();
        private readonly ReconciliationOptions _reconOptions;

        public Mock<IBlockchainProvider> ProviderMock { get; } = new();
        public Mock<IBlockchainProviderFactory> FactoryMock { get; } = new();

        /// <summary>Bridge legs the provider CAN reach — attached so the no-mutation
        /// invariant proves reconciliation never calls one even when the capability exists.</summary>
        public BridgeLegMocks Legs { get; }

        public FakeReconHarness()
        {
            Legs = ProviderMock.WithBridgeLegs();
            ProviderMock.Setup(p => p.ChainType).Returns("Solana");
            FactoryMock.Setup(f => f.GetProvider(It.IsAny<string>(), It.IsAny<ChainNetwork>()))
                .Returns(ProviderMock.Object);
            FactoryMock.Setup(f => f.GetDefaultProvider())
                .Returns(ProviderMock.Object);

            // Low stale thresholds (so a 2-minute-old row IS reconcilable) and
            // a high-but-finite hard-stuck threshold so we can deterministically
            // straddle it with CreatedAt offsets.
            _reconOptions = new ReconciliationOptions
            {
                Enabled = true,
                BatchSize = 100,
                BridgeStaleAfterSeconds = 60,
                BridgeHardStuckAfterSeconds = 900,
                OperationStaleAfterSeconds = 60,
                OperationHardStuckAfterSeconds = 900,
            };
        }

        public ReconciliationService CreateService() =>
            new(
                _fakeBridge,
                FactoryMock.Object,
                _fakeIdempotency,
                Mock.Of<ILogger<ReconciliationService>>(),
                Options.Create(_reconOptions));

        /// <summary>Seed an idempotency record in a given state (models the
        /// orphaned InProgress claim a crash leaves behind).</summary>
        public void SeedIdempotency(
            string key, IdempotencyState state, string operationType = "bridge-redeem") =>
            _fakeIdempotency.Seed(key, operationType, state);

        public IdempotencyRecord? GetIdempotency(string key) =>
            _fakeIdempotency.GetAsync(key, CancellationToken.None).GetAwaiter().GetResult();

        /// <summary>Configure the chain probe for a tx hash to return a
        /// successful <c>AZOAResult</c> carrying the given status dictionary.</summary>
        public void SetupTxStatus(string txHash, Dictionary<string, object> status) =>
            ProviderMock
                .Setup(p => p.GetTransactionStatusAsync(txHash, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AZOAResult<Dictionary<string, object>>
                {
                    IsError = false,
                    Result = status
                });

        /// <summary>Configure the chain probe for a tx hash to return an
        /// errored <c>AZOAResult</c> (tx not found / RPC error — ambiguous).</summary>
        public void SetupTxStatusError(string txHash) =>
            ProviderMock
                .Setup(p => p.GetTransactionStatusAsync(txHash, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AZOAResult<Dictionary<string, object>>
                {
                    IsError = true,
                    Message = "transaction not found",
                    Result = null
                });

        public string SeedBridge(Action<BridgeTransactionResult> configure)
        {
            var row = new BridgeTransactionResult
            {
                Id = $"br_{Guid.NewGuid():N}",
                UserId = Guid.NewGuid(),
                SourceChain = "Solana",
                TargetChain = "Algorand",
                SourceTokenId = "token1",
                SourceAddress = "src",
                TargetAddress = "dst",
                Amount = 1,
                Mode = BridgeMode.Wormhole,
                Status = BridgeStatus.Redeeming,
                CreatedAt = DateTime.UtcNow.AddMinutes(-30),
            };
            configure(row);
            _fakeBridge.SeedBridge(row);
            return row.Id;
        }

        public Guid SeedOperation(Action<BlockchainOperation> configure)
        {
            var op = new BlockchainOperation
            {
                Id = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                WalletId = Guid.NewGuid(),
                OperationType = "Mint",
                Status = OperationStatus.Pending,
                CreatedDate = DateTime.UtcNow.AddMinutes(-30),
                Parameters = new Dictionary<string, string>(),
            };
            configure(op);
            _fakeBridge.SeedOperation(op);
            return op.Id;
        }

        public BridgeTransactionResult GetBridge(string id) =>
            _fakeBridge.GetBridgeAsync(id).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"No bridge with id '{id}' found in fake store.");

        public BlockchainOperation GetOperation(Guid id) =>
            _fakeBridge.GetOperationAsync(id).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"No operation with id '{id}' found in fake store.");

        /// <summary>The central safety invariant: reconciliation OBSERVES, it
        /// NEVER broadcasts/mutates on-chain.</summary>
        public void AssertNoOnChainMutation()
        {
            // value-path-wiring H4: all value amounts are ulong; direct chain calls
            // also carry a trailing SigningContext? parameter.
            ProviderMock.Verify(p => p.MintAsync(
                It.IsAny<string>(), It.IsAny<RailAmount>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<SigningContext?>(), It.IsAny<CancellationToken>()), Times.Never);
            Legs.Target.Verify(leg => leg.MintWrappedAsync(It.IsAny<BridgeMintRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            ProviderMock.Verify(p => p.BurnAsync(
                It.IsAny<string>(), It.IsAny<RailAmount>(), It.IsAny<string>(),
                It.IsAny<SigningContext?>(), It.IsAny<CancellationToken>()), Times.Never);
            Legs.Target.Verify(leg => leg.BurnWrappedAsync(It.IsAny<BridgeBurnRequest>(), It.IsAny<CancellationToken>()), Times.Never);
            ProviderMock.Verify(p => p.TransferAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<RailAmount>(), It.IsAny<SigningContext?>(), It.IsAny<CancellationToken>()), Times.Never);
            ProviderMock.Verify(p => p.SwapAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<decimal>(),
                It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            ProviderMock.Verify(p => p.ExchangeAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            Legs.Source.Verify(leg => leg.LockAsync(It.IsAny<BridgeLockRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        public void Dispose() { /* no resources to release — all in-memory */ }
    }
}
