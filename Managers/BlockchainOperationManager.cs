using System.Text.Json;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Idempotency;
using AZOA.WebAPI.Services.Blockchain;
using AZOA.WebAPI.Services.Blockchain.ClientSigning;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Blockchain.ClientSigning;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Idempotency;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;

namespace AZOA.WebAPI.Managers;

public partial class BlockchainOperationManager : IBlockchainOperationManager
{
    private const string UnexpectedExecutionMessage =
        "Blockchain execution ended unexpectedly; automatic rebroadcast is disabled pending reconciliation.";

    private readonly IBlockchainOperationStore _blockchainOperationStore;
    private readonly IBlockchainProviderFactory _chainFactory;
    private readonly IIdempotencyStore _idempotencyStore;
    private readonly IValueRateSource _valueRateSource;
    private readonly ILogger<BlockchainOperationManager>? _logger;
    private readonly IDeploymentService? _deployments;
    private readonly IWalletStore? _wallets;
    private readonly IValueAccessService? _valueAccess;

    /// <param name="valueRateSource">D16 seam. Optional: a node that has not called
    /// <c>AddValueRateSources</c> (<c>Services/Analytics/AnalyticsRegistration</c>) falls
    /// back to the source that never quotes, and every operation is written explicitly
    /// unpriced rather than mispriced. See <c>Persistence/SurrealDb/Models/AGENTS.md</c>
    /// §value-stamp and <c>Services/Analytics/AGENTS.md</c> §declared-rate-source.</param>
    /// <param name="logger">Optional so the many hand-constructed instances in tests stay
    /// two-line; the container supplies a real one.</param>
    /// <param name="wallets">D-3: identifies an External source wallet, whose transfer is planned for client signing.</param>
    /// <param name="valueAccess">RV-X R-3: the risk-hold-wrapped value gate; absent means user value moves are refused.</param>
    public BlockchainOperationManager(
        IBlockchainOperationStore blockchainOperationStore,
        IBlockchainProviderFactory chainFactory,
        IIdempotencyStore idempotencyStore,
        IValueRateSource? valueRateSource = null,
        ILogger<BlockchainOperationManager>? logger = null,
        IDeploymentService? deployments = null,
        IWalletStore? wallets = null,
        IValueAccessService? valueAccess = null)
    {
        _blockchainOperationStore = blockchainOperationStore;
        _chainFactory = chainFactory;
        _idempotencyStore = idempotencyStore;
        _valueRateSource = valueRateSource ?? UnpricedValueRateSource.Instance;
        _logger = logger;
        _deployments = deployments;
        _wallets = wallets;
        _valueAccess = valueAccess;
    }

    public async Task<AZOAResult<IBlockchainOperation>> ExecuteAsync(IBlockchainOperation operation, AZOARequest? request = null)
    {
        if (operation.OperationType is "DeployContract" or "CallContract")
            return await ExecuteNativeAsync(operation, request);

        string requestedChain;
        try
        {
            requestedChain = operation.Parameters.TryGetValue("ChainType", out var persistedChain)
                && !string.IsNullOrWhiteSpace(persistedChain)
                    ? persistedChain
                    : _chainFactory.GetDefaultProvider().ChainType;
        }
        catch (BlockchainProviderNotFoundException)
        {
            return AZOAResult<IBlockchainOperation>.Failure(
                "The configured default blockchain provider is unavailable.", operation);
        }

        var networkStr = operation.Parameters.GetValueOrDefault("ChainNetwork", "Devnet");
        if (!Enum.TryParse<ChainNetwork>(networkStr, true, out var network)
            || !Enum.IsDefined(network))
        {
            return new AZOAResult<IBlockchainOperation>
            {
                IsError = true,
                Result = operation,
                Message = $"Invalid ChainNetwork '{networkStr}'.",
            };
        }

        IBlockchainProvider chainProvider;
        try
        {
            chainProvider = _chainFactory.GetProvider(requestedChain, network);
        }
        catch (BlockchainProviderNotFoundException)
        {
            return AZOAResult<IBlockchainOperation>.Failure(
                $"No blockchain provider is available for {requestedChain}/{network}.", operation);
        }

        var chainType = chainProvider.ChainType;
        operation.Parameters["ChainType"] = chainType;
        operation.Parameters["ChainNetwork"] = network.ToString();
        operation.Parameters.Remove("TxHash");
        operation.Parameters.Remove("Error");

        // RV-X R-3: refused before the idempotency claim, so a cleared account can retry the same logical operation.
        if (await ValueGateRefusalAsync(operation, chainType) is { } refusal)
            return AZOAResult<IBlockchainOperation>.FailureWithCode(refusal, AzoaErrorCodes.Forbidden, operation);

        // ── Idempotency gate (api-safety-hardening task 11) ──────────────────
        // The on-chain effect for this operation is irreversible. We must NOT
        // key the execution decision off the fresh-GUID operation.Id (a new
        // GUID every call ⇒ no dedupe). Instead derive a DETERMINISTIC,
        // content-addressed key from the stable logical inputs of the op so the
        // "same logical operation" (same chain/type/wallet/params) always maps
        // to the same key and executes its chain effect exactly once, even
        // under duplicate or concurrent requests.
        var idempotencyKey = DeriveIdempotencyKey(operation, chainType, network);

        var claim = await _idempotencyStore.TryClaimAsync(idempotencyKey, operation.OperationType, CancellationToken.None);
        if (!claim.Won)
        {
            // A duplicate / concurrent request already owns (or owned) this
            // logical operation. We MUST NOT re-execute the irreversible
            // effect — reconstruct and return the prior outcome.
            return ReplayFromRecord(operation, claim.Record);
        }

        // We won the claim: persist the operation row, then perform the effect
        // exactly once.
        try
        {
            var result = await _blockchainOperationStore.UpsertAsync(operation, default);
            if (result.IsError)
            {
                await _idempotencyStore.FailAsync(idempotencyKey, result.Message, CancellationToken.None);
                return result;
            }

            switch (operation.OperationType)
            {
                case "Mint":
                    await ExecuteMintAsync(operation, chainProvider);
                    break;
                case "Burn":
                    await ExecuteBurnAsync(operation, chainProvider);
                    break;
                case "Exchange":
                    await ExecuteExchangeAsync(operation, chainProvider);
                    break;
                case "Swap":
                    await ExecuteSwapAsync(operation, chainProvider);
                    break;
                case "Transfer":
                case AzoaScopes.IssueUnitsOperationType:
                    await ExecuteTransferAsync(operation, chainProvider);
                    break;
                case "Composite":
                    break;
                default:
                    operation.Status = OperationStatus.Unknown;
                    break;
            }

            if (operation.Status == OperationStatus.Pending)
            {
                operation.Status = OperationStatus.Completed;
                operation.CompletedDate = DateTime.UtcNow;
            }

            // D-3: the claim stays InProgress until the client-signed plan reaches a chain-proven terminal state;
            // persisting the derived key is what lets ClientSignedOperationService settle it then.
            if (operation.Status == OperationStatus.AwaitingSignature)
                operation.Parameters[ClientSigningParameters.ExecutionIdempotencyKey] = idempotencyKey;

            // D16: freeze the fiat value BEFORE the write that records the outcome, so the
            // rate that was true at settlement is on the row rather than reconstructed later.
            await StampValueAtSettlementAsync(operation, chainType);

            var saved = await _blockchainOperationStore.UpsertAsync(operation, default);

            if (saved.IsError
                && !string.IsNullOrWhiteSpace(
                    operation.Parameters.GetValueOrDefault("TxHash", string.Empty)))
            {
                throw new InvalidOperationException(
                    "Post-broadcast operation persistence returned an error result.");
            }

            // Settle the idempotency record from the terminal operation state. An AwaitingSignature op
            // was not broadcast server-side, so its claim stays InProgress (see the D-3 note above).
            await SettleIdempotencyAsync(idempotencyKey, operation, saved);

            return saved;
        }
        catch (Exception ex)
        {
            await RecoverClaimAfterUnexpectedFailureAsync(idempotencyKey, operation, ex);
            throw;
        }
    }

    /// <summary>
    /// Deterministic, content-addressed idempotency key for an operation. Built
    /// from the stable logical inputs (chain, type, wallet, and the op-type's
    /// value-bearing parameters) so identical logical requests collapse to one
    /// on-chain effect. Explicitly does NOT include <see cref="IBlockchainOperation.Id"/>
    /// (fresh GUID per call) or any timestamp.
    /// </summary>
    private static string DeriveIdempotencyKey(
        IBlockchainOperation operation,
        string chainType,
        ChainNetwork network)
    {
        var p = operation.Parameters;
        var walletAddress = p.GetValueOrDefault("WalletAddress", string.Empty);

        // Per-op-type stable parameters that define "the same logical op".
        var opParams = operation.OperationType switch
        {
            "Mint" => new object[]
            {
                "mint",
                (operation as IMintOperation)?.TokenUri ?? p.GetValueOrDefault("TokenUri", string.Empty),
                // MUST stay the bare decimal digits the retired `ulong.ToString()` produced.
                // RailAmount.ToString() renders "<digits> <dimension>", which would re-hash
                // every in-flight key and silently disarm replay protection on operations
                // already claimed under the old spelling. ToBaseUnitString() is byte-identical
                // to ulong.ToString() over the whole 64-bit range — both emit plain invariant
                // digits with no sign, separators or suffix. Pinned by
                // Managers/IdempotencyKeyStabilityGoldenTests.
                (operation as IMintOperation)?.Amount.ToBaseUnitString() ?? p.GetValueOrDefault("Amount", string.Empty),
                (operation as IMintOperation)?.AssetType ?? p.GetValueOrDefault("AssetType", string.Empty),
            },
            "Burn" => new object[]
            {
                "burn",
                p.GetValueOrDefault("TokenId", string.Empty),
                p.GetValueOrDefault("Amount", string.Empty),
            },
            "Exchange" => new object[]
            {
                "exchange",
                p.GetValueOrDefault("SourceTokenId", (operation as IExchangeOperation)?.SourceHolonId?.ToString() ?? string.Empty),
                p.GetValueOrDefault("TargetTokenId", (operation as IExchangeOperation)?.TargetHolonId?.ToString() ?? string.Empty),
                (operation as IExchangeOperation)?.ExchangeRate ?? string.Empty,
                // OI-63: the SIZE is part of the identity of an exchange. Without it two
                // exchanges of different sizes at one rate between one pair of assets collapse
                // onto a single key, and the second one REPLAYS the first's result instead of
                // executing — a sponsorship that silently did not happen. Appended after the
                // rate so the three components that were already here keep their positions.
                // Pinned by Managers/IdempotencyKeyStabilityGoldenTests.
                ExchangedAmountComponent(operation),
            },
            "Swap" => new object[]
            {
                "swap",
                p.GetValueOrDefault("TokenIn", string.Empty),
                p.GetValueOrDefault("TokenOut", string.Empty),
                p.GetValueOrDefault("AmountIn", string.Empty),
                p.GetValueOrDefault("MinAmountOut", string.Empty),
            },
            // IssueUnits shares the transfer SHAPE deliberately: it is the same three
            // value-bearing fields, so it must not fall through to the type-only default
            // arm, which would collapse every issuance onto one key and REPLAY the first.
            "Transfer" or AzoaScopes.IssueUnitsOperationType => new object[]
            {
                "transfer",
                p.GetValueOrDefault("SourceTokenId", (operation as ITransferOperation)?.SourceHolonId?.ToString() ?? string.Empty),
                (operation as ITransferOperation)?.RecipientAddress ?? p.GetValueOrDefault("RecipientAddress", string.Empty),
                p.GetValueOrDefault("Amount", string.Empty),
            },
            // Composite / Unknown: no value-bearing params; fall back to the
            // op type alone (still deterministic, still deduped).
            _ => new object[] { operation.OperationType.ToLowerInvariant() },
        };

        if (p.TryGetValue("IdempotencyKey", out var parentKey) && !string.IsNullOrWhiteSpace(parentKey))
            opParams = [.. opParams, "parent", parentKey];

        opParams = [.. opParams, "network", network.ToString()];

        return OperationIdGenerator.Generate(chainType, operation.OperationType, walletAddress, opParams);
    }

    /// <summary>The size of an exchange as the key must see it: the leg the initiator gave up.</summary>
    /// <remarks>
    /// Reads the parameter first because that is what the exchange writer records (see
    /// <c>ReserveExchangeManager</c>'s operation row), and falls back to the typed
    /// <see cref="RailAmount"/> the same row carries so the two projections cannot disagree —
    /// both render bare invariant base-unit digits, which is why either spelling hashes alike.
    /// </remarks>
    private static string ExchangedAmountComponent(IBlockchainOperation operation)
    {
        var declared = operation.Parameters.GetValueOrDefault("Amount", string.Empty);
        if (!string.IsNullOrWhiteSpace(declared))
            return declared;

        return operation is IMintOperation typed ? typed.Amount.ToBaseUnitString() : string.Empty;
    }

    /// <summary>
    /// Reconstruct the prior outcome for a duplicate/concurrent request without
    /// re-performing the irreversible effect.
    /// </summary>
    private static AZOAResult<IBlockchainOperation> ReplayFromRecord(
        IBlockchainOperation operation, IdempotencyRecord record)
    {
        switch (record.State)
        {
            case IdempotencyState.Completed:
                // Replay the cached terminal state (incl. TxHash).
                operation.Status = OperationStatus.Completed;
                operation.CompletedDate = record.UpdatedAt;
                if (!string.IsNullOrEmpty(record.ResultPayload))
                    operation.Parameters["TxHash"] = record.ResultPayload!;
                return new AZOAResult<IBlockchainOperation>
                {
                    IsError = false,
                    Result = operation,
                    Message = "Duplicate request: returning the result of the original operation (not re-executed)."
                };

            case IdempotencyState.Failed:
                operation.Status = OperationStatus.Failed;
                if (!string.IsNullOrEmpty(record.Error))
                    operation.Parameters["Error"] = record.Error!;
                return new AZOAResult<IBlockchainOperation>
                {
                    IsError = true,
                    Result = operation,
                    Message = record.Error ?? "Duplicate request: the original operation failed (not re-executed)."
                };

            case IdempotencyState.InProgress:
            default:
                // The original is still executing (or stopped mid-flight). Do
                // NOT re-broadcast. Surface a non-terminal "duplicate/pending"
                // status so the caller can poll/reconcile rather than re-send.
                operation.Status = OperationStatus.Pending;
                return new AZOAResult<IBlockchainOperation>
                {
                    IsError = false,
                    Result = operation,
                    Message = "Duplicate request: the original operation is still in progress (not re-executed)."
                };
        }
    }

    /// <summary>
    /// Settle the idempotency record from the operation's terminal state. Only
    /// states whose on-chain effect has actually happened are made terminal:
    /// <list type="bullet">
    /// <item>Failed ⇒ <see cref="IIdempotencyStore.FailAsync"/>.</item>
    /// <item>A real success (TxHash present, not awaiting client signature) ⇒
    /// <see cref="IIdempotencyStore.CompleteAsync"/> with the TxHash.</item>
    /// <item>AwaitingSignature / no broadcast ⇒ left InProgress (not yet
    /// irreversible; nothing was submitted server-side).</item>
    /// </list>
    /// </summary>
    private async Task SettleIdempotencyAsync(
        string idempotencyKey, IBlockchainOperation operation, AZOAResult<IBlockchainOperation> saved)
    {
        if (saved.IsError || operation.Status == OperationStatus.Failed)
        {
            var error = saved.IsError
                ? saved.Message
                : operation.Parameters.GetValueOrDefault("Error", "Operation failed");
            await _idempotencyStore.FailAsync(idempotencyKey, error, CancellationToken.None);
            return;
        }

        if (operation.Status == OperationStatus.AwaitingSignature)
        {
            // Not broadcast server-side — intentionally NOT completed. Leave
            // the claim InProgress; duplicates replay the awaiting-signature
            // state, and no double-broadcast is possible because no broadcast
            // occurred here at all.
            return;
        }

        if (operation.Status == OperationStatus.PendingConfirmation)
        {
            // value-path-wiring M1: the tx WAS broadcast but is not yet confirmed.
            // Leave the idempotency record InProgress so (a) a duplicate replays
            // "in progress" and NEVER re-broadcasts, and (b) reconciliation can
            // settle the claim Completed/Failed from chain truth once the recorded
            // TxHash resolves. Completing it now would lie; failing it would block a
            // legitimate slow-but-valid tx from settling.
            return;
        }

        if (operation.Status is OperationStatus.Unknown or OperationStatus.Pending)
        {
            // Nothing irreversible happened (unknown op type / no-op). Record
            // a benign failure so the key is terminal and a retry with the
            // same key does not silently hang as a perpetual duplicate.
            await _idempotencyStore.FailAsync(
                idempotencyKey, $"Operation not executed (status: {operation.Status}).", CancellationToken.None);
            return;
        }

        // Terminal success (Minted/Burned/Swapped/Transferred/...). Cache the
        // TxHash so duplicates replay the exact same on-chain result.
        var txHash = operation.Parameters.GetValueOrDefault("TxHash", string.Empty);
        await _idempotencyStore.CompleteAsync(idempotencyKey, txHash, CancellationToken.None);
    }

    private async Task RecoverClaimAfterUnexpectedFailureAsync(
        string idempotencyKey,
        IBlockchainOperation operation,
        Exception originalException)
    {
        var txHash = operation.Parameters.GetValueOrDefault("TxHash", string.Empty);
        operation.Status = string.IsNullOrWhiteSpace(txHash)
            ? OperationStatus.Unknown
            : OperationStatus.PendingConfirmation;
        operation.Parameters["Error"] = UnexpectedExecutionMessage;

        var recoveryPersisted = false;
        try
        {
            var persisted = await _blockchainOperationStore.UpsertAsync(operation, CancellationToken.None);
            recoveryPersisted = !persisted.IsError;
            if (recoveryPersisted && operation.Status == OperationStatus.PendingConfirmation)
                return;

            if (persisted.IsError)
                originalException.Data["AZOA.OperationRecovery"] =
                    "Operation persistence returned an error result.";
        }
        catch (Exception recoveryException)
        {
            originalException.Data["AZOA.OperationRecoveryExceptionType"] =
                recoveryException.GetType().FullName ?? recoveryException.GetType().Name;
        }

        if (recoveryPersisted && operation.Status == OperationStatus.PendingConfirmation)
            return;

        await IdempotencyClaimRecovery.TryFailAsync(
            _idempotencyStore,
            idempotencyKey,
            UnexpectedExecutionMessage,
            originalException);
    }

    public async Task<AZOAResult<IBlockchainOperation>> BuildAndExecuteAsync(Func<BlockchainOperationBuilder, IBlockchainOperation> build, AZOARequest? request = null)
    {
        var builder = new BlockchainOperationBuilder();
        var operation = build(builder);
        // M9: this caller-built path (the holon mint/exchange routes) never reaches platform-key ASA creation or an exchange.
        // User NFT mints go through the NFT lifecycle (mint checks, fee and cost consent, the user's own key); exchanges
        // through the reserve exchange. See Managers/AGENTS.md §caller-built operations.
        if (operation.OperationType is "Mint" or "Exchange")
            return AZOAResult<IBlockchainOperation>.FailureWithCode(operation.OperationType == "Mint"
                ? "Mint user assets through POST /api/nft/mint, which applies the NFT mint checks and signs with your own key."
                : "Exchanges run through the reserve exchange routes.", AzoaErrorCodes.OperationNotAllowed, operation);
        return await ExecuteAsync(operation, request);
    }

    public async Task<AZOAResult<IBlockchainOperation>> GetAsync(Guid id, Guid? userId = null, AZOARequest? request = null)
    {
        // Fail closed: every read names the owner it is for (a missing owner used to read anyone's operation).
        if (userId is null) return new AZOAResult<IBlockchainOperation> { IsError = true, Message = "An owner is required to read an operation." };
        var result = await _blockchainOperationStore.GetByIdAsync(id, default);
        if (result.IsError || result.Result == null) return result;
        if (result.Result.UserId != userId.Value)
            return new AZOAResult<IBlockchainOperation> { IsError = true, Message = "Operation is owned by a different user." };
        await RefreshNativeAsync(result.Result);
        return result;
    }

    public async Task<AZOAResult<IEnumerable<IBlockchainOperation>>> GetByUserAsync(Guid userId, AZOARequest? request = null)
    {
        var result = await _blockchainOperationStore.GetByUserAsync(userId, default);
        if (!result.IsError && result.Result is not null)
            foreach (var operation in result.Result) await RefreshNativeAsync(operation);
        return result;
    }

    /// <summary>Operation kinds that move a user's own value out of a custodial wallet (Mint/Burn/IssueUnits do not).</summary>
    private static readonly string[] UserValueMoves = ["Transfer", "Exchange", "Swap"];

    /// <summary>Refusal while the owner's value gate (KYC + reversal pause) is closed; see Managers/AGENTS.md §Custodial value gate.</summary>
    private async Task<string?> ValueGateRefusalAsync(IBlockchainOperation operation, string chainType)
    {
        if (!UserValueMoves.Contains(operation.OperationType, StringComparer.Ordinal)
            || operation.UserId is not { } owner || owner == Guid.Empty) return null;
        if (operation is ITransferOperation { RecipientAddress: { Length: > 0 } recipient } && operation.OperationType == "Transfer"
            && await OwnsAddressAsync(owner, chainType, recipient)) return null;
        if (_valueAccess is null) return ValueGateUnavailable;
        var tenant = operation.ActingTenantId is { } acting && acting != Guid.Empty ? acting : (Guid?)null;
        var gate = await _valueAccess.RequireValueAccessAsync(owner, tenant);
        return gate.IsError || !gate.Result ? (string.IsNullOrWhiteSpace(gate.Message) ? ValueGateClosed : gate.Message) : null;
    }

    /// <summary>True when the address is one of the owner's own wallets on the chain (a return to self moves no value away).</summary>
    private async Task<bool> OwnsAddressAsync(Guid owner, string chainType, string address)
    {
        if (_wallets is null) return false;
        var owned = await _wallets.GetByUserAsync(owner, CancellationToken.None);
        return owned is { IsError: false, Result: { } wallets } && wallets.Any(wallet => wallet.UserId == owner
            && string.Equals(wallet.ChainType, chainType, StringComparison.OrdinalIgnoreCase)
            && ChainAddressIdentity.Equivalent(chainType, wallet.Address, address));
    }

    private const string ValueGateUnavailable = "The value gate is not available on this node; value cannot move.";
    private const string ValueGateClosed = "This account cannot move value right now.";

    private async Task ExecuteMintAsync(IBlockchainOperation operation, IBlockchainProvider chainProvider)
    {
        if (operation is not IMintOperation mint) return;
        var walletAddress = operation.Parameters.GetValueOrDefault("WalletAddress", string.Empty);
        // D5: the typed Amount field is the single source of truth for the mint value —
        // same field the idempotency key is derived from. No Parameters["Amount"]
        // side-channel, no int clamp.
        // D13/D15: the field, the operation row and the operation_log.amount column are
        // all RailAmount/BigInteger-wide now, so this path carries whatever the provider
        // surface accepts; the last narrowing left is each chain SDK's own edge.
        var amount = mint.Amount;
        // Mint = ASA-create — a platform/ASA-admin op (the platform is the asset
        // manager/reserve/freeze/clawback). tenant-consent-delegation AC4b: a Grant /
        // FungibleTokenCreate mint is platform-SIGNED yet tenant-DRIVEN — stamp the
        // acting tenant so the seam runs the live consent check before decrypt.
        var result = await chainProvider.MintAsync(
            mint.TokenUri ?? string.Empty, amount, mint.AssetType ?? string.Empty, walletAddress,
            BuildSigningContext(operation, chainProvider.ChainType, platformOp: true));
        ApplyChainResult(operation, result, OperationStatus.Minted);
    }

    private async Task ExecuteBurnAsync(IBlockchainOperation operation, IBlockchainProvider chainProvider)
    {
        var tokenId = operation.Parameters.GetValueOrDefault("TokenId", string.Empty);
        var amount = ReadRailAmount(operation, fallback: 0);
        var walletAddress = operation.Parameters.GetValueOrDefault("WalletAddress", string.Empty);
        // Burn = AssetDestroy — a platform/ASA-admin op signed by the asset manager.
        var result = await chainProvider.BurnAsync(tokenId, amount, walletAddress,
            BuildSigningContext(operation, chainProvider.ChainType, platformOp: true));
        ApplyChainResult(operation, result, OperationStatus.Burned);
    }

    private async Task ExecuteExchangeAsync(IBlockchainOperation operation, IBlockchainProvider chainProvider)
    {
        if (operation is not IExchangeOperation exchange) return;
        var walletAddress = operation.Parameters.GetValueOrDefault("WalletAddress", string.Empty);
        var sourceTokenId = operation.Parameters.GetValueOrDefault("SourceTokenId", exchange.SourceHolonId?.ToString() ?? string.Empty);
        var targetTokenId = operation.Parameters.GetValueOrDefault("TargetTokenId", exchange.TargetHolonId?.ToString() ?? string.Empty);
        var result = await chainProvider.ExchangeAsync(sourceTokenId, targetTokenId, exchange.ExchangeRate ?? string.Empty, walletAddress);
        ApplyChainResult(operation, result, OperationStatus.Exchanged);
    }

    private async Task ExecuteSwapAsync(IBlockchainOperation operation, IBlockchainProvider chainProvider)
    {
        var tokenIn = operation.Parameters.GetValueOrDefault("TokenIn", string.Empty);
        var tokenOut = operation.Parameters.GetValueOrDefault("TokenOut", string.Empty);
        var amountIn = decimal.Parse(operation.Parameters.GetValueOrDefault("AmountIn", "0"));
        var minAmountOut = decimal.Parse(operation.Parameters.GetValueOrDefault("MinAmountOut", "0"));
        var walletAddress = operation.Parameters.GetValueOrDefault("WalletAddress", string.Empty);
        var result = await chainProvider.SwapAsync(tokenIn, tokenOut, amountIn, minAmountOut, walletAddress);
        ApplyChainResult(operation, result, OperationStatus.Swapped);
    }

    private async Task ExecuteTransferAsync(IBlockchainOperation operation, IBlockchainProvider chainProvider)
    {
        if (operation is not ITransferOperation transfer) return;
        var walletAddress = operation.Parameters.GetValueOrDefault("WalletAddress", string.Empty);
        var sourceTokenId = operation.Parameters.GetValueOrDefault("SourceTokenId", transfer.SourceHolonId?.ToString() ?? string.Empty);
        // value-path-wiring H4: amount defaults to 1 (single-asset move) when no
        // explicit Amount parameter is present, preserving the prior contract.
        var amount = ReadRailAmount(operation, fallback: 1);
        // value-path-wiring C1: a transfer FROM a user's custodial wallet must sign
        // with the USER's key — build a per-user SigningContext from the op row so
        // the custody IDOR guard runs on the real value path. A platform-owned move
        // (no owning wallet/user on the row) signs with the platform key.
        if (await ExternalSourceWalletAsync(operation, walletAddress, chainProvider.ChainType) is { } external)
        {
            await PlanClientSignatureAsync(operation, chainProvider, external, sourceTokenId, walletAddress,
                transfer.RecipientAddress ?? string.Empty, amount);
            return;
        }
        var signingContext = BuildSigningContext(operation, chainProvider.ChainType);
        var result = await chainProvider.TransferAsync(
            sourceTokenId, walletAddress, transfer.RecipientAddress ?? string.Empty, amount, signingContext);
        ApplyChainResult(operation, result, OperationStatus.Transferred);
    }

    /// <summary>
    /// D-3: the owner's own External wallet when it is this user-driven transfer's source, else null. A tenant-driven op never
    /// qualifies (no tenant can sign for the owner's key) and falls through to custody, which refuses an External wallet.
    /// </summary>
    private async Task<IWallet?> ExternalSourceWalletAsync(IBlockchainOperation operation, string walletAddress, string chainType)
    {
        if (_wallets is null || operation.ActingTenantId is { } tenant && tenant != Guid.Empty
            || operation.UserId is not { } user || user == Guid.Empty || operation.WalletId is not { } walletId || walletId == Guid.Empty)
            return null;
        var wallet = await _wallets.GetByIdAsync(walletId, CancellationToken.None);
        return wallet is { IsError: false, Result: { WalletType: WalletType.External } found } && found.UserId == user
            && string.Equals(found.Address, walletAddress, chainType == "Ethereum" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? found : null;
    }

    /// <summary>D-3: saves the exact unsigned transfer for the External wallet to sign; nothing is signed or sent here.</summary>
    private static async Task PlanClientSignatureAsync(IBlockchainOperation operation, IBlockchainProvider chainProvider, IWallet wallet,
        string sourceTokenId, string walletAddress, string recipient, RailAmount amount)
    {
        if (!chainProvider.TryGetModule<IClientSignedTransferModule>(out var module) || module is null)
        {
            operation.Status = OperationStatus.Failed;
            operation.Parameters["Error"] = $"{chainProvider.ChainType} offers no client-signed transfer for External wallets.";
            return;
        }
        var intent = new ValueTransferIntent(chainProvider.ChainType, chainProvider.ActiveNetwork, sourceTokenId, walletAddress, recipient,
            amount.ToBaseUnitString(), SigningContext.ForUser(wallet.UserId, wallet.Id).ForChain(chainProvider.ChainType), operation.Id.ToString("N"));
        AZOAResult<ClientSigningPlan> planned;
        try { planned = await module.PlanClientSignedTransferAsync(intent, CancellationToken.None); }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or InvalidDataException or JsonException)
        {
            planned = AZOAResult<ClientSigningPlan>.Failure($"The chain could not plan the transfer: {exception.GetType().Name}.");
        }
        if (planned.IsError || planned.Result is null)
        {
            operation.Status = OperationStatus.Failed;
            operation.Parameters["Error"] = planned.Message;
            return;
        }
        operation.Status = OperationStatus.AwaitingSignature;
        operation.Parameters[ClientSigningParameters.Plan] = JsonSerializer.Serialize(planned.Result);
        operation.Parameters["Instruction"] = "Sign the saved plan with the source wallet, then submit the signed bytes.";
    }

    /// <summary>
    /// value-path-wiring C1/D1: build the signer-resolution context from the op
    /// row. When the op carries an owning user + wallet, the move is a per-user
    /// custodial op and must sign with that user's key (custody IDOR-guarded);
    /// otherwise it is a platform-authority move signed by the platform key.
    /// <para>
    /// tenant-consent-delegation AC4/AC4b: when the op carries an
    /// <see cref="IBlockchainOperation.ActingTenantId"/> (a tenant drove this value
    /// op via a child credential), stamp the acting tenant + signing scope + grantor
    /// onto the context so the custody seam runs the LIVE consent check before any
    /// decrypt — on BOTH the platform and the user signing path. The grantor is the
    /// op's owning user (the on-whose-behalf user); for a platform op with no
    /// owning user a tenant-driven sign with no resolvable grantor is denied at the
    /// gate (fail-closed).
    /// </para>
    /// </summary>
    /// <param name="chainType">The chain this op will settle on. Stamped onto EVERY
    /// context built here (custody option 4) so the chain-aware platform door derives
    /// THAT chain's key. Doing it once, at the single place the context is built, makes
    /// every provider correct with no provider edits and leaves none able to drift: an
    /// unstamped context silently takes the door's Algorand-pinned legacy path, which
    /// fails closed for every other chain. Irrelevant to a per-user op — those keys come
    /// from the wallet record, which is already chain-correct — but harmless there.</param>
    /// <param name="platformOp">When true, the base context is the platform key
    /// (Mint/Burn = ASA-admin) rather than a per-user resolve.</param>
    private static SigningContext BuildSigningContext(
        IBlockchainOperation operation, string chainType, bool platformOp = false)
    {
        SigningContext baseCtx;
        if (!platformOp
            && operation.UserId is { } userId && userId != Guid.Empty
            && operation.WalletId is { } walletId && walletId != Guid.Empty)
        {
            baseCtx = SigningContext.ForUser(userId, walletId);
        }
        else
        {
            baseCtx = SigningContext.Platform;
        }

        baseCtx = baseCtx.ForChain(chainType);

        // No acting tenant ⇒ user-driven / platform-internal; no grant required.
        if (operation.ActingTenantId is not { } tenantId || tenantId == Guid.Empty)
            return baseCtx;

        // S6 guardrail: the declared signing scope MUST be a legitimate scope for this
        // operation type. A mislabelled op (e.g. a Transfer stamped nft:mint) would let
        // the gate check the wrong capability — deny it before it can reach a decrypt.
        // Throwing here is caught by ExecuteAsync and marks the op Failed (fail-closed).
        if (!AzoaScopes.IsScopeValidForOperation(operation.OperationType, operation.SigningScope))
            throw new InvalidOperationException(
                $"Signing scope '{operation.SigningScope}' is not valid for operation type " +
                $"'{operation.OperationType}'; refusing to build a tenant-driven signing context.");

        // Tenant-driven: thread the acting tenant + scope + grantor to the seam.
        // The grantor is the op's owning user (the user on whose behalf the tenant
        // acts) — present on both user-key and platform-signed-on-behalf ops.
        var grantor = operation.UserId is { } a && a != Guid.Empty ? a : Guid.Empty;
        return baseCtx.ActingAs(tenantId, operation.SigningScope ?? string.Empty, grantor);
    }

    /// <summary>
    /// D16: stamps the operation with its fiat value at settlement, or leaves it
    /// explicitly unstamped when nothing can price it.
    /// </summary>
    /// <remarks>
    /// Three ways an operation ends up unpriced, all of them legitimate and all of them
    /// recorded as "no stamp at all" rather than a zero: the row records no quantity to
    /// price (DeployContract/CallContract move none, and a Burn/Transfer/Exchange/Swap whose
    /// amount parameter is absent or unreadable refuses rather than defaults), nothing was
    /// broadcast (Failed / AwaitingSignature / unrecognised type), or no rate source could
    /// quote. The third is the normal case on a node whose consumer has declared no rates,
    /// and it must stay visibly absent: a defaulted or invented rate on a value record is
    /// worse than a missing one, and the analytics surface reads a null stamp as "never
    /// priced" while a stamped <c>"0"</c> rate means a source genuinely quoted zero.
    /// <para>A rate source that throws is treated exactly like one that declines. The
    /// chain effect has already happened by this point; letting a price lookup fail the
    /// operation would turn an oracle outage into a settled-but-Failed row, and
    /// substituting a guess would put a fabricated number on a financial record.</para>
    /// </remarks>
    private async Task StampValueAtSettlementAsync(IBlockchainOperation operation, string chainType)
    {
        if (operation.ValueStamp is not null)
            return;
        if (!HasBroadcastForValueStamp(operation.Status))
            return;
        if (!TryResolveStampableAmount(operation, out var amount))
            return;

        ValueRateQuote? quote;
        try
        {
            quote = await _valueRateSource.TryQuoteAsync(
                amount.Dimension, chainType, DateTimeOffset.UtcNow, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Value rate source failed for operation {OperationId} ({OperationType} on {ChainType}); "
                + "recording the operation unpriced rather than stamping a guessed value.",
                operation.Id, operation.OperationType, chainType);
            return;
        }

        if (quote is null)
            return;

        operation.ValueStamp = ValueStamp.From(amount, quote);
    }

    /// <summary>True only for statuses that mean a transaction actually went to the chain.</summary>
    private static bool HasBroadcastForValueStamp(string status) =>
        status is not (OperationStatus.Failed
            or OperationStatus.AwaitingSignature
            or OperationStatus.Unknown
            or OperationStatus.Pending);

    /// <summary>
    /// The quantity this operation moved AND the asset that quantity is counted in, when the
    /// row records both. DeployContract/CallContract move no quantity and are never stamped.
    /// </summary>
    /// <remarks>
    /// Every branch dimensions the amount with the SAME asset the execution path hands the
    /// provider, because a stamp whose dimension does not name its asset is the D16 trap:
    /// <see cref="ValueDimension.NativeChainAsset"/> means "whatever asset this call itself
    /// named", so a rate source handed that on a project-token move would price N project
    /// units at the chain's native rate — N micro-Algos on a sponsor's statement. Naming the
    /// asset here is what lets a source price it correctly, or refuse it.
    /// <para>Swap and Exchange stamp the leg they GIVE UP (<c>AmountIn</c> in <c>TokenIn</c>,
    /// <c>Amount</c> in <c>SourceTokenId</c>): it is the consideration the initiator paid, it
    /// is the only leg whose quantity the row records, and it is dimensioned so no source can
    /// mistake it for the other side. The received leg is NOT stamped and must never be
    /// inferred from this figure.</para>
    /// <para>Burn/Transfer/Exchange/Swap take NO amount fallback: the execution paths may
    /// default a missing amount (a transfer of one asset), but a value stamp computed against
    /// a defaulted quantity is a fabricated figure on a financial record. D16 is explicit that
    /// an absent value must read back as unpriced, never as a real number, so an unreadable
    /// amount refuses the stamp instead.</para>
    /// </remarks>
    private static bool TryResolveStampableAmount(IBlockchainOperation operation, out RailAmount amount)
    {
        if (StampableAmountReaders.TryGetValue(operation.OperationType ?? string.Empty, out var read))
            return read(operation, out amount);

        amount = RailAmount.Zero;
        return false;
    }

    /// <summary>Reads the one quantity a stampable operation moved, dimensioned in its own asset.</summary>
    private delegate bool StampableAmountReader(IBlockchainOperation operation, out RailAmount amount);

    /// <summary>
    /// The write side of the value stamp, as a TABLE keyed by operation type rather than a switch.
    /// </summary>
    /// <remarks>
    /// A switch could grow a <c>case "Foo":</c> that no test could enumerate, and that is exactly
    /// how the read side came to answer <c>"pricing": "Priced"</c> beside <c>"isStampable": false</c>
    /// twice: the write side learned a type and the shared set never did. A table's keys ARE
    /// enumerable, so <see cref="BuildStampableAmountReaders"/> below can — and does — refuse to
    /// build unless they are exactly <see cref="ValueStampOperationTypes.All"/>. There is now no
    /// way to teach the write side a type without declaring it in the one set the read side reads.
    /// </remarks>
    private static readonly IReadOnlyDictionary<string, StampableAmountReader> StampableAmountReaders =
        BuildStampableAmountReaders();

    /// <summary>
    /// Builds the reader table and holds it to <see cref="ValueStampOperationTypes.All"/> in BOTH
    /// directions. A declared type with no reader, or a reader for an undeclared type, refuses to
    /// initialise rather than shipping a surface that contradicts itself about one row.
    /// </summary>
    private static IReadOnlyDictionary<string, StampableAmountReader> BuildStampableAmountReaders()
    {
        var readers = new Dictionary<string, StampableAmountReader>(StringComparer.Ordinal)
        {
            [ValueStampOperationTypes.Mint] = ReadMintedAmount,
            [ValueStampOperationTypes.Burn] = ReadBurnedAmount,
            [ValueStampOperationTypes.Transfer] = ReadTransferredAmount,
            [ValueStampOperationTypes.IssueUnits] = ReadTransferredAmount,
            [ValueStampOperationTypes.Exchange] = ReadExchangedAmount,
            [ValueStampOperationTypes.Swap] = ReadSwappedAmount,
        };

        var declaredWithoutReader = ValueStampOperationTypes.All.Except(readers.Keys, StringComparer.Ordinal).ToArray();
        var readerWithoutDeclaration = readers.Keys.Except(ValueStampOperationTypes.All, StringComparer.Ordinal).ToArray();

        if (declaredWithoutReader.Length > 0 || readerWithoutDeclaration.Length > 0)
        {
            throw new InvalidOperationException(
                "The value stamp write side and "
                + $"{nameof(ValueStampOperationTypes)}.{nameof(ValueStampOperationTypes.All)} disagree. "
                + $"Declared with no reader: [{string.Join(", ", declaredWithoutReader)}]. "
                + $"Read here but not declared: [{string.Join(", ", readerWithoutDeclaration)}]. "
                + "A type present on one side only reads back as priced-and-unstampable at once, "
                + "which is a contradiction on a financial surface.");
        }

        return readers;
    }

    /// <summary>
    /// The typed field already carries the count; name the asset when the row does, and otherwise
    /// leave the caller's own dimension untouched. A row typed Mint that is not an
    /// <see cref="IMintOperation"/> carries no count to stamp.
    /// </summary>
    private static bool ReadMintedAmount(IBlockchainOperation operation, out RailAmount amount)
    {
        if (operation is not IMintOperation mint)
        {
            amount = RailAmount.Zero;
            return false;
        }

        amount = NameAsset(mint.Amount, MintedAssetId(operation));
        return true;
    }

    private static bool ReadBurnedAmount(IBlockchainOperation operation, out RailAmount amount) =>
        TryReadRailAmount(
            operation, "Amount", operation.Parameters.GetValueOrDefault("TokenId", string.Empty), out amount);

    /// <summary>Shared by Transfer and IssueUnits: the same SHAPE, and not the same direction.</summary>
    private static bool ReadTransferredAmount(IBlockchainOperation operation, out RailAmount amount) =>
        TryReadRailAmount(operation, "Amount", TransferredAssetId(operation), out amount);

    private static bool ReadExchangedAmount(IBlockchainOperation operation, out RailAmount amount) =>
        TryReadRailAmount(operation, "Amount", ExchangedAssetId(operation), out amount);

    private static bool ReadSwappedAmount(IBlockchainOperation operation, out RailAmount amount) =>
        TryReadRailAmount(
            operation, "AmountIn", operation.Parameters.GetValueOrDefault("TokenIn", string.Empty), out amount);

    /// <summary>The asset a mint issued, when the row names one; blank otherwise (an ASA-create names none yet).</summary>
    private static string MintedAssetId(IBlockchainOperation operation) =>
        FirstNonBlankParameter(operation, "AssetId", "TokenId");

    /// <summary>The asset a transfer moved — resolved exactly as <see cref="ExecuteTransferAsync"/> resolves it.</summary>
    private static string TransferredAssetId(IBlockchainOperation operation) =>
        operation.Parameters.GetValueOrDefault(
            "SourceTokenId", (operation as ITransferOperation)?.SourceHolonId?.ToString() ?? string.Empty);

    /// <summary>The asset an exchange gave up — resolved exactly as <see cref="ExecuteExchangeAsync"/> resolves it.</summary>
    private static string ExchangedAssetId(IBlockchainOperation operation) =>
        operation.Parameters.GetValueOrDefault(
            "SourceTokenId", (operation as IExchangeOperation)?.SourceHolonId?.ToString() ?? string.Empty);

    /// <summary>The first of <paramref name="parameterNames"/> the row actually carries, or blank.</summary>
    private static string FirstNonBlankParameter(IBlockchainOperation operation, params string[] parameterNames)
    {
        foreach (var name in parameterNames)
        {
            var value = operation.Parameters.GetValueOrDefault(name, string.Empty);
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return string.Empty;
    }

    /// <summary>
    /// Re-labels <paramref name="amount"/> with the asset the row names, when it names one and
    /// the amount does not already carry its own. An amount whose dimension was set
    /// deliberately keeps it: naming it a second time, differently, would be the manager
    /// overruling the caller's own statement of what moved.
    /// </summary>
    private static RailAmount NameAsset(RailAmount amount, string assetId) =>
        string.IsNullOrWhiteSpace(assetId) || amount.Dimension.Code.Length > 0
            ? amount
            : amount.WithDimension(ValueDimension.ChainAsset(assetId));

    /// <summary>
    /// The named base-unit parameter as a <see cref="RailAmount"/> counted in
    /// <paramref name="assetId"/>, or <c>false</c> when the parameter is absent or
    /// unparseable. The refusing twin of <see cref="ReadRailAmount"/>, for the value-stamp
    /// path where a defaulted count would become a real-looking fiat figure — and the one
    /// place the stamped dimension is chosen, which is why it takes the asset explicitly
    /// instead of defaulting to <see cref="ValueDimension.NativeChainAsset"/>.
    /// </summary>
    private static bool TryReadRailAmount(
        IBlockchainOperation operation,
        string parameterName,
        string assetId,
        out RailAmount amount) =>
        RailAmount.TryParse(
            operation.Parameters.GetValueOrDefault(parameterName, string.Empty),
            ValueDimension.ChainAsset(assetId),
            out amount);

    /// <summary>
    /// Reads the value amount from the op's <c>Amount</c> parameter — a canonical
    /// decimal base-unit string — falling back to the supplied count when the parameter
    /// is absent or unparseable.
    /// <para>D13/D15: parsed straight into a <see cref="RailAmount"/>, so this path is
    /// NOT capped at <see cref="ulong.MaxValue"/>. The parameter was always a string;
    /// only the former ulong parse imposed the ceiling.</para>
    /// </summary>
    private static RailAmount ReadRailAmount(IBlockchainOperation operation, int fallback)
    {
        var raw = operation.Parameters.GetValueOrDefault("Amount", string.Empty);
        return RailAmount.TryParse(raw, ValueDimension.NativeChainAsset, out var parsed)
            ? parsed
            : RailAmount.OfChainAsset(fallback);
    }

    private static void ApplyChainResult<T>(IBlockchainOperation operation, AZOAResult<T> chainResult, string successStatus)
    {
        if (chainResult.IsError)
        {
            operation.Status = OperationStatus.Failed;
            operation.Parameters["Error"] = chainResult.Message;
            return;
        }

        var message = chainResult.Message ?? "";
        // D-3: client signing is entered only through a saved, verifiable plan (PlanClientSignatureAsync). A provider that
        // merely SAYS a client must sign leaves nothing to verify a signature against, so it fails closed.
        var requiresSignature = message.Contains("Requires client-side signing") ||
                                message.Contains("Requires client-side") ||
                                message.Contains("Sign and submit");

        // value-path-wiring M1: a "submitted, pending confirmation" success means the
        // tx WAS broadcast (it carries a real tx id in Result) but did not confirm in
        // the poll window. Record the op PendingConfirmation + Parameters["TxHash"]
        // (NOT Failed, NOT a terminal success) so reconciliation settles it from
        // chain truth and a duplicate replays "in progress" rather than re-broadcasts.
        var pendingConfirmation = message.StartsWith(
            OperationStatus.PendingConfirmationMarker, StringComparison.Ordinal);

        if (requiresSignature)
        {
            operation.Status = OperationStatus.Failed;
            operation.Parameters["Error"] = "The provider asked for a client signature without a verifiable saved plan.";
        }
        else if (pendingConfirmation)
        {
            operation.Status = OperationStatus.PendingConfirmation;
            if (chainResult.Result != null)
                operation.Parameters["TxHash"] = chainResult.Result.ToString() ?? string.Empty;
        }
        else
        {
            operation.Status = successStatus;
            if (chainResult.Result != null)
                operation.Parameters["TxHash"] = chainResult.Result.ToString() ?? string.Empty;
        }
    }
}
