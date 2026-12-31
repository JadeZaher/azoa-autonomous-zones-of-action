// SPDX-License-Identifier: UNLICENSED

using System.Text;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Persistence.SurrealDb.Models.Commerce;
using AZOA.WebAPI.Providers.Stripe.Commerce;
using AZOA.WebAPI.Services.Commerce.Credentials;
using AZOA.WebAPI.Services.Commerce.Funds;
using AZOA.WebAPI.Services.Commerce.Ledger;
using Microsoft.Extensions.Options;

namespace AZOA.WebAPI.Services.Commerce.Payouts;

public sealed record RunCommercePayoutRequest(string Environment);

public sealed record PayoutInstructionSummary(
    string InstructionId,
    string PayeeId,
    long AmountMinor,
    string Status,
    string? StripeTransferId);

public sealed record RunCommercePayoutResponse(
    string? BatchId,
    int PaidCount,
    int SendingCount,
    int FailedCount,
    int SkippedIneligibleCount,
    long TotalPaidMinor,
    IReadOnlyList<PayoutInstructionSummary> Instructions);

/// <summary>Executes payout runs with I6 fail-closed ceiling, I15 sub-balance gating, and I2 find-first sending state machine.</summary>
public sealed class CommercePayoutService(
    ICommerceMoneyStore store,
    ICommerceCredentialResolver resolver,
    ICommerceStripeClient stripeClient,
    ICommercePayeeEligibilityReader eligibilityReader,
    CommerceBalanceReader balanceReader,
    TenantFundsService fundsService,
    IOptions<CommerceMoneyOptions> options,
    TimeProvider? clock = null)
{
    public const string UnitLiabilityCeilingUnsetCode = "unit_liability_ceiling_unset";
    public const string InsufficientBalanceCode = "insufficient_balance";
    private const int MaxLinesPerPart = 50;
    private const int MaxDetailBytesPerPart = 65_536;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AZOAResult<RunCommercePayoutResponse>> RunPayoutsAsync(
        string subProductId,
        RunCommercePayoutRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var env = request.Environment?.Trim().ToLowerInvariant() ?? string.Empty;
        if (env is not (CommerceEnvironments.Test or CommerceEnvironments.Live))
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode("Environment must be 'test' or 'live'.", AzoaErrorCodes.InvalidRequest);

        // I6 fail-closed: unset or negative liability ceiling refuses every payout send.
        var ceiling = options.Value.UnitLiabilityCeilingMinor;
        if (ceiling is null or < 0)
        {
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                "UnitLiabilityCeilingMinor must be explicitly configured as a non-negative integer before sending payouts.",
                UnitLiabilityCeilingUnsetCode);
        }

        var activeResolution = await resolver.ResolveForNewWorkAsync(subProductId, env, ct);
        if (!activeResolution.Resolved)
        {
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                activeResolution.Refusal?.Message ?? "No active binding for sub-product.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var canonicalBindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, activeResolution.Context!.BindingId);
        var rowResolution = await resolver.ResolveForRowAsync(new CommerceBindingRow(canonicalBindingId, subProductId, env), ct);
        if (!rowResolution.Resolved)
        {
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                rowResolution.Refusal?.Message ?? "Binding cannot execute transfers.",
                AzoaErrorCodes.DependencyUnavailable);
        }
        var rowCtx = rowResolution.Context!;

        var results = new List<PayoutInstructionSummary>();
        int paidCount = 0;
        int sendingCount = 0;
        int failedCount = 0;
        int skippedCount = 0;
        long totalPaidMinor = 0;

        // I2 find-first: adopt already-created transfers for 'sending' or 'pending' instructions; defer confirmed-unsent replays until gates run.
        var existingInstructions = await store.ListPayoutInstructionsByScopeAsync(subProductId, env, canonicalBindingId, ct);
        var scopeLedgerEvents = await store.ListLedgerEventsByScopeAsync(subProductId, env, ct);
        var confirmedUnsent = new List<(PayoutInstruction Instruction, string Key, string CanonicalId, string TransferGroup)>();

        foreach (var inFlight in existingInstructions.Where(i => i.Status is "sending" or "pending"))
        {
            var transferGroup = TransferGroupForInstruction(inFlight.Id);
            var inFlightKey = CommerceRecordIds.KeyOf(PayoutInstruction.SchemaNameConst, inFlight.Id);
            var canonicalInFlightId = CommerceRecordIds.Canonical(PayoutInstruction.SchemaNameConst, inFlightKey);
            var listCall = await stripeClient.ListTransfersByGroupAsync(rowCtx, transferGroup, ct);

            if (!listCall.Succeeded || listCall.Outcome?.Value is null || listCall.Outcome.Value.HasMore)
            {
                // Refused/ambiguous or truncated list: leave 'sending' and earnings 'instructed'.
                results.Add(new PayoutInstructionSummary(canonicalInFlightId, inFlight.PayeeId, inFlight.AmountMinor, "sending", inFlight.StripeTransferId));
                sendingCount++;
                continue;
            }

            var list = listCall.Outcome.Value;
            if (list.Transfers.Count > 0)
            {
                var found = list.Transfers.FirstOrDefault(t => string.Equals(t.IntentId, inFlightKey, StringComparison.Ordinal));
                if (found is not null)
                {
                    await SettlePaidInstructionAsync(inFlight, found.TransferId, scopeLedgerEvents, ct);
                    results.Add(new PayoutInstructionSummary(canonicalInFlightId, inFlight.PayeeId, inFlight.AmountMinor, "paid", found.TransferId));
                    paidCount++;
                    totalPaidMinor += inFlight.AmountMinor;
                }
                else
                {
                    results.Add(new PayoutInstructionSummary(canonicalInFlightId, inFlight.PayeeId, inFlight.AmountMinor, "sending", inFlight.StripeTransferId));
                    sendingCount++;
                }
                continue;
            }

            // NEW-HIGH-1: confirmed absent on non-truncated list — defer replay until eligibility, I6, I15, and I10 CAS pass.
            confirmedUnsent.Add((inFlight, inFlightKey, canonicalInFlightId, transferGroup));
        }

        // Reload releasable earnings after any find-first settlement.
        var releasable = await store.ListEarningsByScopeAndStatusAsync(subProductId, env, canonicalBindingId, "releasable", ct);
        if (confirmedUnsent.Count == 0 && releasable.Count == 0)
        {
            return AZOAResult<RunCommercePayoutResponse>.Success(new RunCommercePayoutResponse(
                null, paidCount, sendingCount, failedCount, skippedCount, totalPaidMinor, results));
        }

        var orderRefundStateCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        async Task<bool> IsOrderBlockedByRefundAsync(string orderId)
        {
            if (orderRefundStateCache.TryGetValue(orderId, out var cached))
                return cached;
            var ord = await store.GetOrderAsync(orderId, ct);
            var blocked = ord is null || ord.Status is "refunded" or "canceled";
            if (!blocked)
            {
                var ordRefunds = await store.ListRefundsByOrderAsync(orderId, ct);
                blocked = ordRefunds.Any(r => r.Status is not ("failed" or "canceled"));
            }
            orderRefundStateCache[orderId] = blocked;
            return blocked;
        }

        var groupedByPayee = releasable
            .GroupBy(e => CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, e.PayeeId), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var eligibleGroups = new List<(string PayeeId, string ConnectedAccountStripeId, List<CommerceEarning> Earnings, long AmountMinor)>();
        foreach (var group in groupedByPayee)
        {
            var eligibility = await eligibilityReader.IsEligibleForPayoutAsync(group.Key, ct);
            if (!eligibility.Eligible || !eligibility.ReadyToReceive)
            {
                skippedCount++;
                continue;
            }

            var destAccount = await ResolveDestinationStripeAccountAsync(group.Key, ct);
            if (string.IsNullOrWhiteSpace(destAccount))
            {
                skippedCount++;
                continue;
            }

            var unblockedEarnings = new List<CommerceEarning>();
            foreach (var earning in group)
            {
                if (await IsOrderBlockedByRefundAsync(earning.OrderId))
                {
                    skippedCount++;
                    continue;
                }
                unblockedEarnings.Add(earning);
            }

            var amount = unblockedEarnings.Sum(e => e.AmountMinor);
            if (amount > 0)
                eligibleGroups.Add((group.Key, destAccount, unblockedEarnings, amount));
        }

        if (confirmedUnsent.Count == 0 && eligibleGroups.Count == 0)
        {
            return AZOAResult<RunCommercePayoutResponse>.Success(new RunCommercePayoutResponse(
                null, paidCount, sendingCount, failedCount, skippedCount, totalPaidMinor, results));
        }

        var totalSendMinor = eligibleGroups.Sum(g => g.AmountMinor);

        // Node formula & I15: verify platform headroom (available - ceiling - otherClearedMinor) AND tenant sub-balance.
        var nodeResolution = await resolver.ResolveNodeAsync(env, CommerceNodeCommand.BalanceCheck, ct);
        if (!nodeResolution.Resolved)
        {
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                nodeResolution.Refusal?.Message ?? "Node balance check unavailable.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var balanceCall = await stripeClient.GetBalanceAsync(nodeResolution.Context!, ct);
        if (!balanceCall.Succeeded || balanceCall.Outcome?.Value is null)
        {
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                "Unable to verify platform available balance prior to payout run.",
                AzoaErrorCodes.DependencyUnavailable);
        }

        var availableUsdMinor = balanceCall.Outcome.Value.Available
            .Where(e => string.Equals(e.Currency, "usd", StringComparison.OrdinalIgnoreCase))
            .Sum(e => e.AmountMinor);

        var allBindings = await store.ListAllBindingsAsync(ct);
        long otherClearedMinor = 0;
        foreach (var other in allBindings)
        {
            var otherCanonical = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, other.Id);
            if (!string.Equals(other.Environment, env, StringComparison.Ordinal)
                || !string.Equals(other.StripeAccountId, rowCtx.StripeAccountId, StringComparison.Ordinal)
                || other.State is not ("active" or "draining" or "retiring")
                || (string.Equals(other.SubProductId, subProductId, StringComparison.Ordinal)
                    && string.Equals(otherCanonical, canonicalBindingId, StringComparison.Ordinal)))
            {
                continue;
            }
            var otherBal = await balanceReader.ReadTenantSubBalanceAsync(other.SubProductId, other.Environment, otherCanonical, ct);
            otherClearedMinor += Math.Max(0, otherBal.ClearedMinor);
        }

        var platformHeadroom = availableUsdMinor - ceiling.Value - otherClearedMinor;
        var subBalance = await balanceReader.ReadTenantSubBalanceAsync(subProductId, env, canonicalBindingId, ct);
        long remainingHeadroom = platformHeadroom;
        long remainingSubBalance = subBalance.AvailableToSendMinor;

        var now = _clock.GetUtcNow();

        // CRITICAL-3 / I10: CAS-bump TenantFunds.Version BEFORE replaying confirmed-unsent transfers, claiming earnings, or sending new transfers.
        await fundsService.EnsureInitializedAsync(subProductId, env, canonicalBindingId, ct);
        var fundsRow = await store.GetTenantFundsAsync(subProductId, env, canonicalBindingId, ct);
        if (fundsRow is null || !await store.TryBumpTenantFundsVersionAsync(subProductId, env, canonicalBindingId, fundsRow.Version, now, ct))
        {
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                "Concurrent payout or refund modified tenant funds; retry.",
                AzoaErrorCodes.Conflict);
        }

        // NEW-HIGH-1: replay confirmed-unsent instructions ONLY when eligibility, headroom, and sub-balance allow.
        int blockedReplayByBalance = 0;
        foreach (var (inFlight, inFlightKey, canonicalInFlightId, transferGroup) in confirmedUnsent)
        {
            var eligibility = await eligibilityReader.IsEligibleForPayoutAsync(inFlight.PayeeId, ct);
            var destAccount = eligibility.Eligible && eligibility.ReadyToReceive
                ? await ResolveDestinationStripeAccountAsync(inFlight.PayeeId, ct)
                : null;
            if (string.IsNullOrWhiteSpace(destAccount))
            {
                results.Add(new PayoutInstructionSummary(canonicalInFlightId, inFlight.PayeeId, inFlight.AmountMinor, "sending", inFlight.StripeTransferId));
                sendingCount++;
                continue;
            }

            if (remainingHeadroom < inFlight.AmountMinor || remainingSubBalance < inFlight.AmountMinor)
            {
                results.Add(new PayoutInstructionSummary(canonicalInFlightId, inFlight.PayeeId, inFlight.AmountMinor, "sending", inFlight.StripeTransferId));
                sendingCount++;
                blockedReplayByBalance++;
                continue;
            }

            var replayReq = new CommerceTransferRequest(
                IntentId: inFlightKey,
                ConnectedAccountId: destAccount,
                AmountMinorUnits: inFlight.AmountMinor,
                Currency: "usd",
                TransferGroup: transferGroup,
                IdempotencyKey: $"azoa-cx-xfer-{inFlightKey}-{inFlight.CreationToken}");

            var replayCall = await stripeClient.CreateTransferAsync(rowCtx, replayReq, ct);
            if (replayCall.Succeeded && replayCall.Outcome?.Value is { } replayedTransfer)
            {
                await SettlePaidInstructionAsync(inFlight, replayedTransfer.TransferId, scopeLedgerEvents, ct);
                remainingHeadroom -= inFlight.AmountMinor;
                remainingSubBalance -= inFlight.AmountMinor;
                results.Add(new PayoutInstructionSummary(canonicalInFlightId, inFlight.PayeeId, inFlight.AmountMinor, "paid", replayedTransfer.TransferId));
                paidCount++;
                totalPaidMinor += inFlight.AmountMinor;
            }
            else if (replayCall.Outcome is { Kind: StripeOutcomeKind.Refused } && replayCall.Refusal is null)
            {
                await store.UpdatePayoutInstructionAsync(inFlightKey, "failed", null, ct);
                await RevertInstructedEarningsAsync(inFlight, scopeLedgerEvents, ct);
                results.Add(new PayoutInstructionSummary(canonicalInFlightId, inFlight.PayeeId, inFlight.AmountMinor, "failed", null));
                failedCount++;
            }
            else
            {
                remainingHeadroom -= inFlight.AmountMinor;
                remainingSubBalance -= inFlight.AmountMinor;
                results.Add(new PayoutInstructionSummary(canonicalInFlightId, inFlight.PayeeId, inFlight.AmountMinor, "sending", inFlight.StripeTransferId));
                sendingCount++;
            }
        }

        if (eligibleGroups.Count == 0)
        {
            var replayResponse = new RunCommercePayoutResponse(
                null, paidCount, sendingCount, failedCount, skippedCount, totalPaidMinor, results);
            if (blockedReplayByBalance > 0 && paidCount == 0 && failedCount == 0)
            {
                return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                    $"Platform headroom ({remainingHeadroom}) or sub-product available balance ({remainingSubBalance}) is below confirmed-unsent replay amount.",
                    InsufficientBalanceCode,
                    replayResponse);
            }
            return AZOAResult<RunCommercePayoutResponse>.Success(replayResponse);
        }

        if (remainingHeadroom < totalSendMinor)
        {
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                $"Platform balance headroom ({remainingHeadroom}) after liability ceiling ({ceiling.Value}) and other tenant balances ({otherClearedMinor}) is below payout total ({totalSendMinor}).",
                InsufficientBalanceCode);
        }
        if (remainingSubBalance < totalSendMinor)
        {
            return AZOAResult<RunCommercePayoutResponse>.FailureWithCode(
                $"Sub-product available balance ({remainingSubBalance}) is below payout total ({totalSendMinor}).",
                InsufficientBalanceCode);
        }

        var batchKey = CommerceHashChain.NewKey();
        var canonicalBatchId = CommerceRecordIds.Canonical(PayoutBatch.SchemaNameConst, batchKey);
        var digestPayload = string.Join(";", eligibleGroups.Select(g => $"{g.PayeeId}:{g.AmountMinor}"));
        var batchDigest = CommerceHashChain.HashPayload(digestPayload);

        await store.CreatePayoutBatchAsync(new PayoutBatch
        {
            Id = batchKey,
            SubProductId = subProductId,
            Environment = env,
            BindingId = canonicalBindingId,
            Status = "sending",
            Digest = batchDigest,
            Version = 0,
            CreatedAt = now,
        }, ct);

        var partNo = 1L;
        var chunks = eligibleGroups.Chunk(MaxLinesPerPart).ToList();
        var anyAmbiguous = false;

        foreach (var chunk in chunks)
        {
            var partKey = CommerceHashChain.NewKey();
            var canonicalPartId = CommerceRecordIds.Canonical(PayoutBatchPart.SchemaNameConst, partKey);
            var partDetailBytes = Math.Min(MaxDetailBytesPerPart, Encoding.UTF8.GetByteCount(string.Join(";", chunk.Select(c => $"{c.PayeeId}:{c.AmountMinor}"))));
            await store.CreatePayoutBatchPartAsync(new PayoutBatchPart
            {
                Id = partKey,
                BatchId = canonicalBatchId,
                PartNo = partNo++,
                Status = "sending",
                LineCount = chunk.Length,
                DetailBytes = partDetailBytes,
                ApprovedDigest = CommerceHashChain.HashPayload(string.Join(";", chunk.Select(c => $"{c.PayeeId}:{c.AmountMinor}"))),
                Version = 0,
                CreatedAt = now,
            }, ct);

            var partAmbiguous = false;
            foreach (var item in chunk)
            {
                var instKey = CommerceHashChain.NewKey();
                var canonicalInstId = CommerceRecordIds.Canonical(PayoutInstruction.SchemaNameConst, instKey);

                // CRITICAL-3: CAS-claim each included earning 'releasable' -> 'instructed' BEFORE calling Stripe, skipping refunded/canceled orders.
                var claimedEarnings = new List<CommerceEarning>(item.Earnings.Count);
                foreach (var earning in item.Earnings)
                {
                    // Re-check order/refund state immediately before claiming (NEW-CRITICAL-1).
                    var ord = await store.GetOrderAsync(earning.OrderId, ct);
                    if (ord is null || ord.Status is "refunded" or "canceled")
                    {
                        skippedCount++;
                        continue;
                    }
                    var ordRefunds = await store.ListRefundsByOrderAsync(earning.OrderId, ct);
                    if (ordRefunds.Any(r => r.Status is not ("failed" or "canceled")))
                    {
                        skippedCount++;
                        continue;
                    }
                    if (await store.TryUpdateEarningStatusAsync(earning.Id, "releasable", "instructed", ct))
                        claimedEarnings.Add(earning);
                }

                var claimedAmountMinor = claimedEarnings.Sum(e => e.AmountMinor);
                if (claimedEarnings.Count == 0 || claimedAmountMinor <= 0)
                    continue;

                var creationToken = CommerceHashChain.NewKey();
                // NEW-HIGH-2: insert directly in 'sending' before calling Stripe so a crash never orphans a 'pending' row.
                var instruction = new PayoutInstruction
                {
                    Id = instKey,
                    PartId = canonicalPartId,
                    PayeeId = item.PayeeId,
                    SubProductId = subProductId,
                    Environment = env,
                    BindingId = canonicalBindingId,
                    StripeAccountId = rowCtx.StripeAccountId,
                    AmountMinor = claimedAmountMinor,
                    CreationToken = creationToken,
                    Status = "sending",
                    Version = 0,
                    CreatedAt = now,
                };
                await store.CreatePayoutInstructionAsync(instruction, ct);

                // Record deterministic earning -> instruction mapping via 'instructed:{instKey}:{canonicalEarningId}'.
                foreach (var earning in claimedEarnings)
                {
                    var canonicalEarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earning.Id);
                    await fundsService.AppendPayeeLedgerEventAsync(
                        subProductId,
                        env,
                        canonicalBindingId,
                        "instructed",
                        item.PayeeId,
                        canonicalEarningId,
                        earning.OrderId,
                        earning.AmountMinor,
                        $"instructed:{instKey}:{canonicalEarningId}",
                        ct);
                }

                var xferRequest = new CommerceTransferRequest(
                    IntentId: instKey,
                    ConnectedAccountId: item.ConnectedAccountStripeId,
                    AmountMinorUnits: claimedAmountMinor,
                    Currency: "usd",
                    TransferGroup: TransferGroupForInstruction(instKey),
                    IdempotencyKey: $"azoa-cx-xfer-{instKey}-{creationToken}");

                var xferCall = await stripeClient.CreateTransferAsync(rowCtx, xferRequest, ct);
                if (xferCall.Succeeded && xferCall.Outcome?.Value is { } transfer)
                {
                    await SettlePaidEarningsAsync(instruction, transfer.TransferId, claimedEarnings, ct);
                    results.Add(new PayoutInstructionSummary(canonicalInstId, item.PayeeId, claimedAmountMinor, "paid", transfer.TransferId));
                    paidCount++;
                    totalPaidMinor += claimedAmountMinor;
                }
                else if (xferCall.Outcome is { Kind: StripeOutcomeKind.Refused } && xferCall.Refusal is null)
                {
                    await store.UpdatePayoutInstructionAsync(instKey, "failed", null, ct);
                    foreach (var earning in claimedEarnings)
                        await store.TryUpdateEarningStatusAsync(earning.Id, "instructed", "releasable", ct);
                    results.Add(new PayoutInstructionSummary(canonicalInstId, item.PayeeId, claimedAmountMinor, "failed", null));
                    failedCount++;
                }
                else
                {
                    // Ambiguous outcome (timeout / 5xx / network): MUST stay 'sending' and earnings 'instructed' until find-first resolves it.
                    partAmbiguous = true;
                    anyAmbiguous = true;
                    results.Add(new PayoutInstructionSummary(canonicalInstId, item.PayeeId, claimedAmountMinor, "sending", null));
                    sendingCount++;
                }
            }

            await store.UpdatePayoutBatchPartStatusAsync(partKey, partAmbiguous ? "sending" : "sent", ct);
        }

        await store.UpdatePayoutBatchStatusAsync(batchKey, anyAmbiguous ? "sending" : "complete", ct);

        return AZOAResult<RunCommercePayoutResponse>.Success(new RunCommercePayoutResponse(
            canonicalBatchId, paidCount, sendingCount, failedCount, skippedCount, totalPaidMinor, results));
    }

    private async Task<string?> ResolveDestinationStripeAccountAsync(string payeeId, CancellationToken ct)
    {
        var payee = await store.GetPayeeAsync(payeeId, ct);
        if (payee is null || string.IsNullOrWhiteSpace(payee.ConnectedAccountId)
            || payee.Status is "invited" or "held" or "suspended" or "offboarded")
        {
            return null;
        }
        if (payee.ConnectedAccountId.StartsWith("acct_", StringComparison.Ordinal))
            return payee.ConnectedAccountId;
        var connected = await store.GetConnectedAccountAsync(payee.ConnectedAccountId, ct);
        return connected?.StripeAccountId;
    }

    private async Task<List<CommerceEarning>> GetInstructedEarningsForInstructionAsync(
        PayoutInstruction instruction,
        IReadOnlyList<CommerceLedgerEvent> scopeLedgerEvents,
        CancellationToken ct)
    {
        var instKey = CommerceRecordIds.KeyOf(PayoutInstruction.SchemaNameConst, instruction.Id);
        var prefix = $"instructed:{instKey}:";
        var earningIds = scopeLedgerEvents
            .Where(le => string.Equals(le.Kind, "instructed", StringComparison.Ordinal)
                && le.IdempotencyKey.StartsWith(prefix, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(le.EarningId))
            .Select(le => CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, le.EarningId!))
            .ToHashSet(StringComparer.Ordinal);

        if (earningIds.Count == 0)
            return [];

        var payeeEarnings = await store.ListEarningsByPayeeAsync(instruction.PayeeId, ct);
        return payeeEarnings
            .Where(e => string.Equals(e.Status, "instructed", StringComparison.Ordinal)
                && earningIds.Contains(CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, e.Id)))
            .ToList();
    }

    private async Task RevertInstructedEarningsAsync(
        PayoutInstruction instruction,
        IReadOnlyList<CommerceLedgerEvent> scopeLedgerEvents,
        CancellationToken ct)
    {
        var earnings = await GetInstructedEarningsForInstructionAsync(instruction, scopeLedgerEvents, ct);
        foreach (var earning in earnings)
            await store.TryUpdateEarningStatusAsync(earning.Id, "instructed", "releasable", ct);
    }

    internal async Task SettleFoundTransferAsync(
        PayoutInstruction instruction,
        string transferId,
        CancellationToken ct = default)
    {
        var scopeLedgerEvents = await store.ListLedgerEventsByScopeAsync(instruction.SubProductId, instruction.Environment, ct);
        await SettlePaidInstructionAsync(instruction, transferId, scopeLedgerEvents, ct);
    }

    private async Task SettlePaidInstructionAsync(
        PayoutInstruction instruction,
        string transferId,
        IReadOnlyList<CommerceLedgerEvent> scopeLedgerEvents,
        CancellationToken ct)
    {
        var earnings = await GetInstructedEarningsForInstructionAsync(instruction, scopeLedgerEvents, ct);
        await SettlePaidEarningsAsync(instruction, transferId, earnings, ct);
    }

    private async Task SettlePaidEarningsAsync(
        PayoutInstruction instruction,
        string transferId,
        IReadOnlyList<CommerceEarning> instructedEarnings,
        CancellationToken ct)
    {
        var canonicalBindingId = CommerceRecordIds.Canonical(CommerceCredentialBinding.SchemaNameConst, instruction.BindingId);
        var canonicalPayeeId = CommerceRecordIds.Canonical(CommercePayee.SchemaNameConst, instruction.PayeeId);

        // NEW-HIGH-2: transition earnings and append ledger/funds events FIRST; mark PayoutInstruction 'paid' LAST.
        foreach (var earning in instructedEarnings)
        {
            await store.TryUpdateEarningStatusAsync(earning.Id, "instructed", "paid", ct);
            var canonicalEarningId = CommerceRecordIds.Canonical(CommerceEarning.SchemaNameConst, earning.Id);
            await fundsService.AppendPayeeLedgerEventAsync(
                instruction.SubProductId,
                instruction.Environment,
                canonicalBindingId,
                "transferred",
                canonicalPayeeId,
                canonicalEarningId,
                earning.OrderId,
                earning.AmountMinor,
                $"transferred:{transferId}:{canonicalEarningId}",
                ct);
        }

        await fundsService.AppendEventAsync(
            instruction.SubProductId,
            instruction.Environment,
            canonicalBindingId,
            "transfer_out",
            -instruction.AmountMinor,
            transferId,
            ct: ct);

        await store.UpdatePayoutInstructionAsync(instruction.Id, "paid", transferId, ct);
    }

    private static string TransferGroupForInstruction(string instructionId)
        => "inst:" + CommerceRecordIds.KeyOf(PayoutInstruction.SchemaNameConst, instructionId);
}
