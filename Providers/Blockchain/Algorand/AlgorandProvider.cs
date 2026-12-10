using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Algorand;
using Algorand.Algod.Model;
using Algorand.Algod.Model.Transactions;
using Algorand.Utils;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Blockchain.Bridge;
using AZOA.WebAPI.Services.Signing;
using AZOA.WebAPI.Core.Signing;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Signing;
using AZOA.WebAPI.Services.Custody;
using AZOA.WebAPI.Models;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Providers.Blockchain.Base;
using AlgoAccount = Algorand.Algod.Model.Account;

namespace AZOA.WebAPI.Providers.Blockchain.Algorand;

/// <summary>
/// Algorand blockchain provider using direct REST API calls to Algod and Indexer.
/// Avoids SDK versioning issues while providing full devnet/testnet/mainnet connectivity.
/// </summary>
public partial class AlgorandProvider : BaseBlockchainProvider, IAlgorandASAModule, IAtomicTransferGroupModule,
    IAtomicTransferGroupObservationModule, IBridgeSourceLeg, IRecipientPreparationModule, INftTransactionModule,
    IDexTransactionModule, IExchangeTransactionModule
{
    // Assigned in BuildClients() during the provider's one-time network binding; the
    // null-forgiving initializer documents that and clears CS8618 without a
    // misleading nullable annotation (the field is never observably null).
    private HttpClient _algodHttpClient = null!;
    private HttpClient? _indexerHttpClient;
    private readonly HttpMessageHandler? _httpMessageHandler;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly BlockchainConfigurationManager _configManager;

    // Signing seam (signing-core-keystone). The provider builds canonical
    // transactions and delegates the actual Ed25519 signing to the chain-agnostic
    // signer resolved by ChainType.
    private readonly ITransactionSignerFactory? _signerFactory;

    // value-path-wiring C1: the audited custody choke point. When present, every
    // value-moving signature routes through it — per-user ops via the IDOR-guarded
    // WithSigningKeyAsync, platform/ASA-admin ops via WithPlatformSigningKeyAsync.
    // The unconditional config-mnemonic load for USER ops is gone; the platform
    // mnemonic is reachable ONLY through the platform door (custody or the fallback
    // platform resolver below).
    //
    // Factory-bound providers are cached per network while IKeyCustodyService is scoped, so production
    // resolves a fresh custody instance per signing op via _custodyScopeFactory
    // (the AlgorandFaucet precedent). _custodyService is the direct-inject seam for
    // unit tests; _keyService is the platform-only fallback for the signing-core
    // tests (and interim testnet) when no custody is wired at all.
    private readonly IKeyCustodyService? _custodyService;
    private readonly IServiceScopeFactory? _custodyScopeFactory;
    private readonly WalletKeyService? _keyService;

    // Provider-scoped faucet: the Algorand test-ALGO dispenser (idempotency-ledger +
    // Algorand2 SDK build/sign/submit) lives behind IAlgorandFaucet; the provider
    // owns the chain's top-up path and delegates the mechanics here. Optional so the
    // test ctors (no faucet wired) construct cleanly — DispenseFromFaucetAsync then
    // surfaces the same "not configured" error a missing mnemonic would.
    private readonly IAlgorandFaucet? _faucet;

    public override string ChainType => "Algorand";
    public string CapabilityName => "Algorand.ASA";

    /// <inheritdoc/>
    public bool SupportsAtomicTransferGroups => true;

    /// <inheritdoc/>
    public async Task<AZOAResult<AtomicTransferGroupObservation>> ObserveAtomicTransferGroupAsync(
        AtomicTransferGroupObservationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var evidence = AtomicTransferGroupObservationEvidence.TryCreate(
            request.TransferGroup,
            request.Submission);
        return evidence.IsError || evidence.Result is null
            ? Error<AtomicTransferGroupObservation>(evidence.Message)
            : await ObserveAtomicTransferGroupAsync(evidence.Result, ct);
    }

    /// <inheritdoc/>
    public async Task<AZOAResult<AtomicTransferGroupObservation>> ObserveAtomicTransferGroupAsync(
        AtomicTransferGroupObservationEvidence evidence,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ct.ThrowIfCancellationRequested();

        if (!string.Equals(evidence.ChainType, ChainType, StringComparison.OrdinalIgnoreCase)
            || evidence.Network != ActiveNetwork)
        {
            return Error<AtomicTransferGroupObservation>(
                $"Atomic transfer group observation binding {evidence.ChainType}/{evidence.Network} does not match " +
                $"this Algorand provider binding {ChainType}/{ActiveNetwork}.");
        }
        if (!ulong.TryParse(evidence.Primary.AssetId, NumberStyles.None,
                CultureInfo.InvariantCulture, out var assetId)
            || assetId == 0
            || evidence.Primary.AssetId != evidence.Treasury.AssetId)
        {
            return Error<AtomicTransferGroupObservation>(
                "An atomic Algorand transfer group observation requires one numeric ASA asset id.");
        }
        if (!IsCanonicalAlgorandGroupId(evidence.ChainGroupId)
            || !IsCanonicalAlgorandTransactionId(evidence.PrimaryTransactionId)
            || !IsCanonicalAlgorandTransactionId(evidence.TreasuryTransactionId)
            || string.Equals(evidence.PrimaryTransactionId, evidence.TreasuryTransactionId, StringComparison.Ordinal)
            || string.Equals(evidence.ChainGroupId, evidence.PrimaryTransactionId, StringComparison.Ordinal)
            || string.Equals(evidence.ChainGroupId, evidence.TreasuryTransactionId, StringComparison.Ordinal))
        {
            return Error<AtomicTransferGroupObservation>(
                "An atomic Algorand transfer group observation requires distinct canonical group and transaction identifiers.");
        }

        var primary = await ObserveAtomicTransferLegAsync(
            evidence.PrimaryTransactionId, evidence.ChainGroupId,
            evidence.Primary, assetId, ct);
        var treasury = await ObserveAtomicTransferLegAsync(
            evidence.TreasuryTransactionId, evidence.ChainGroupId,
            evidence.Treasury, assetId, ct);
        return new AZOAResult<AtomicTransferGroupObservation>
        {
            Result = new AtomicTransferGroupObservation(AggregateObservation(primary, treasury), primary, treasury),
        };
    }

    // Algorand exposes a server-side faucet; "configured?" is resolved at dispense
    // time so the caller gets the precise "set Blockchain:Faucet:Algorand:Mnemonic"
    // message rather than a generic "not supported".
    public override bool SupportsFaucet => true;

    /// <inheritdoc/>
    public async Task<AZOAResult<AtomicTransferGroupSubmission>> SubmitAtomicTransferGroupAsync(
        AtomicTransferGroupRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        if (!string.Equals(request.ChainType, ChainType, StringComparison.Ordinal)
            || request.Network != ActiveNetwork)
        {
            return Error<AtomicTransferGroupSubmission>(
                $"Atomic transfer group binding {request.ChainType}/{request.Network} does not match " +
                $"this Algorand provider binding {ChainType}/{ActiveNetwork}.");
        }

        if (_signerFactory is null)
            return Error<AtomicTransferGroupSubmission>(
                "Cannot submit an Algorand atomic transfer group: no transaction signer is configured.");
        if (!ulong.TryParse(request.Primary.AssetId, out var assetId)
            || request.Primary.AssetId != request.Treasury.AssetId)
        {
            return Error<AtomicTransferGroupSubmission>(
                "An atomic Algorand transfer group requires one numeric ASA asset id.");
        }
        if (!ValidateAddressFormat(request.Primary.FromAddress)
            || !ValidateAddressFormat(request.Primary.ToAddress)
            || !ValidateAddressFormat(request.Treasury.ToAddress))
        {
            return Error<AtomicTransferGroupSubmission>(
                "An atomic Algorand transfer group requires valid source and recipient addresses.");
        }

        AlgodSuggestedParams paramsInfo;
        try
        {
            var fetchedParams = await ExecuteWithRetryAsync(
                async () => await AlgodHttpClient.GetFromJsonAsync<AlgodSuggestedParams>(
                    "/v2/transactions/params", cancellationToken: ct),
                ct: ct,
                safety: RetrySafety.Idempotent);
            if (fetchedParams is null)
            {
                return Error<AtomicTransferGroupSubmission>(
                    "Algod returned no suggested params for the atomic transfer group.");
            }

            paramsInfo = fetchedParams;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            return Error<AtomicTransferGroupSubmission>(
                "Failed to fetch suggested params for the atomic transfer group.", ex);
        }
        catch (JsonException ex)
        {
            return Error<AtomicTransferGroupSubmission>(
                "Failed to fetch suggested params for the atomic transfer group.", ex);
        }
        catch (NotSupportedException ex)
        {
            return Error<AtomicTransferGroupSubmission>(
                "Failed to fetch suggested params for the atomic transfer group.", ex);
        }

        var source = new Address(request.Primary.FromAddress);
        Transaction[] transactions =
        {
            new AssetTransferTransaction
            {
                Sender = source,
                XferAsset = assetId,
                AssetReceiver = new Address(request.Primary.ToAddress),
                AssetAmount = request.Primary.Amount,
            },
            new AssetTransferTransaction
            {
                Sender = source,
                XferAsset = assetId,
                AssetReceiver = new Address(request.Treasury.ToAddress),
                AssetAmount = request.Treasury.Amount,
            },
        };
        foreach (var transaction in transactions)
            ApplySuggestedParams(transaction, paramsInfo);

        TxGroup.AssignGroupID(transactions);
        if (transactions[0].Group is null || transactions[1].Group is null
            || !transactions[0].Group.Equals(transactions[1].Group))
        {
            return Error<AtomicTransferGroupSubmission>(
                "Algorand group-id assignment did not bind both transfer legs to one group.");
        }

        var chainGroupId = transactions[0].Group.ToString();
        if (string.IsNullOrWhiteSpace(chainGroupId))
        {
            return Error<AtomicTransferGroupSubmission>(
                "Algorand group-id assignment returned no chain group identifier.");
        }

        var primaryTransactionId = transactions[0].TxID();
        var treasuryTransactionId = transactions[1].TxID();
        var signed = await SignAtomicTransferGroupViaCustodyAsync(
            transactions, request.Primary.SigningContext, ct);
        if (signed.IsError || signed.Result is null)
        {
            return Error<AtomicTransferGroupSubmission>(
                $"Signing failed for the atomic transfer group: {signed.Message}", signed.Exception);
        }

        try
        {
            var payload = JoinSignedGroup(signed.Result);
            await ExecuteWithRetryAsync(
                async () =>
                {
                    using var content = new ByteArrayContent(payload);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/x-binary");
                    var response = await AlgodHttpClient.PostAsync("/v2/transactions", content, ct);
                    response.EnsureSuccessStatusCode();
                },
                ct: ct,
                safety: RetrySafety.Broadcast);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            return Error<AtomicTransferGroupSubmission>(
                "Atomic transfer group broadcast was not acknowledged; reconcile against chain truth before re-sending.",
                ex);
        }

        var confirmation = await WaitForAtomicTransferGroupConfirmationAsync(
            primaryTransactionId, treasuryTransactionId, ct);
        if (confirmation.IsError)
            return Error<AtomicTransferGroupSubmission>(confirmation.Message, confirmation.Exception);

        var submission = AtomicTransferGroupSubmission.Accepted(
            request,
            chainGroupId,
            primaryTransactionId,
            treasuryTransactionId,
            confirmation.Result);
        return new AZOAResult<AtomicTransferGroupSubmission>
        {
            Result = submission,
            Message = confirmation.Message,
        };
    }

    public AlgorandProvider(IConfiguration config, ILogger<AlgorandProvider> logger)
        : this(config, logger, signerFactory: null, keyService: null)
    {
    }

    public AlgorandProvider(
        IConfiguration config,
        ILogger<AlgorandProvider> logger,
        ITransactionSignerFactory? signerFactory,
        WalletKeyService? keyService)
        : this(config, logger, signerFactory, keyService, custodyService: null, custodyScopeFactory: null)
    {
    }

    public AlgorandProvider(
        IConfiguration config,
        ILogger<AlgorandProvider> logger,
        ITransactionSignerFactory? signerFactory,
        WalletKeyService? keyService,
        IKeyCustodyService? custodyService,
        IServiceScopeFactory? custodyScopeFactory,
        IAlgorandFaucet? faucet = null,
        HttpMessageHandler? httpMessageHandler = null,
        IHttpClientFactory? httpClientFactory = null)
        : base(config, logger)
    {
        _configManager = new BlockchainConfigurationManager(config);
        _signerFactory = signerFactory;
        _keyService = keyService;
        _custodyService = custodyService;
        _custodyScopeFactory = custodyScopeFactory;
        _faucet = faucet;
        _httpMessageHandler = httpMessageHandler;
        _httpClientFactory = httpClientFactory;
    }

    /// <inheritdoc/>
    protected override void OnInitialize(BlockchainNetworkConfig config, ChainNetwork network)
    {
        BuildClients(config);
    }

    private HttpClient AlgodHttpClient
    {
        get
        {
            EnsureStandaloneInitialized(() =>
            {
                var network = _configManager.GetDefaultNetwork(ChainType);
                return (_configManager.GetNetworkConfig(ChainType, network), network);
            });
            return _algodHttpClient;
        }
    }

    private HttpClient? IndexerHttpClient
    {
        get
        {
            _ = AlgodHttpClient;
            return _indexerHttpClient;
        }
    }

    private void BuildClients(BlockchainNetworkConfig config)
    {
        _algodHttpClient = CreateHttpClient(config.NodeUrl, config.ApiToken, config.TimeoutMs);
        _indexerHttpClient = !string.IsNullOrWhiteSpace(config.IndexerUrl)
            ? CreateHttpClient(config.IndexerUrl, config.ApiToken, config.TimeoutMs)
            : null;
    }

    private HttpClient CreateHttpClient(string baseUrl, string? apiToken, int? timeoutMs)
    {
        var client = ChainRpcHttp.Create(ChainType, _httpMessageHandler, _httpClientFactory);
        client.BaseAddress = new Uri(baseUrl);
        client.Timeout = TimeSpan.FromMilliseconds(timeoutMs ?? 30000);
        if (!string.IsNullOrWhiteSpace(apiToken))
            client.DefaultRequestHeaders.Add("X-Algo-API-Token", apiToken);
        return client;
    }

    // H4 (retired deploy registry): real SHA-512/256 checksum validation via Algorand2's
    // Address.IsValid — replaces the prior length+charset-only regex check.
    private static bool ValidateAddressFormat(string address)
    {
        return !string.IsNullOrWhiteSpace(address) && Address.IsValid(address);
    }

    // ─── Account / Wallet ───

    public override async Task<AZOAResult<string>> GetBalanceAsync(
        string address, string? tokenId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(address))
            return Error<string>("Address is required");

        if (!ValidateAddressFormat(address))
            return Error<string>("Invalid Algorand address format (must be 58-char base32)");

        try
        {
            var account = await AlgodHttpClient.GetFromJsonAsync<AlgodAccountInfo>(
                $"/v2/accounts/{address}", cancellationToken: ct);

            if (account == null)
                return Error<string>("Account not found");

            if (string.IsNullOrWhiteSpace(tokenId))
            {
                var algo = account.Amount / 1_000_000.0;
                return Ok(algo.ToString("F6"), $"Retrieved {algo:F6} ALGO for {address}");
            }

            // Look up ASA balance
            var asset = account.Assets?.FirstOrDefault(a => a.AssetId == long.Parse(tokenId));
            return Ok(
                asset?.Amount.ToString() ?? "0",
                asset != null
                    ? $"Retrieved {asset.Amount} of ASA {tokenId}"
                    : $"No holding of ASA {tokenId} by {address}");
        }
        catch (Exception ex)
        {
            return Error<string>("Balance fetch failed.", ex);
        }
    }

    public override async Task<AZOAResult<bool>> ValidateAddressAsync(
        string address, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(address))
            return new AZOAResult<bool> { IsError = true, Result = false, Message = "Address is required" };

        if (!ValidateAddressFormat(address))
            return new AZOAResult<bool> { IsError = true, Result = false, Message = "Invalid Algorand address format" };

        try
        {
            var account = await AlgodHttpClient.GetFromJsonAsync<AlgodAccountInfo>(
                $"/v2/accounts/{address}", cancellationToken: ct);
            return account != null
                ? Ok(true, "Valid Algorand address — confirmed on network")
                : new AZOAResult<bool> { IsError = true, Result = false, Message = "Address not found on network" };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Algorand address validation failed for {Address}.", address);
            return new AZOAResult<bool> { IsError = true, Result = false, Message = "Validation failed.", Exception = ex };
        }
    }

    // ─── Faucet (dev / test networks only) ───

    /// <summary>
    /// Provider-scoped Algorand top-up: delegates to the idempotent
    /// <see cref="IAlgorandFaucet"/> dispenser (the one real server-side broadcaster).
    /// A client-supplied <paramref name="idempotencyKey"/> wins; otherwise the faucet
    /// derives a deterministic content key from (chain, recipient, amount). The
    /// mainnet guard is the caller's responsibility (and enforced upstream).
    /// </summary>
    public override async Task<AZOAResult<FaucetDispenseResult>> DispenseFromFaucetAsync(
        string toAddress, decimal amount, string? idempotencyKey = null, CancellationToken ct = default)
    {
        if (_faucet is null || !_faucet.IsConfigured)
            return Error<FaucetDispenseResult>(
                "Algorand faucet is not configured (set Blockchain:Faucet:Algorand:Mnemonic).");

        try
        {
            var txHash = string.IsNullOrWhiteSpace(idempotencyKey)
                ? await _faucet.DispenseAsync(toAddress, amount, ct)
                : await _faucet.DispenseAsync(toAddress, amount, idempotencyKey, ct);

            return Ok(
                new FaucetDispenseResult(txHash, IsClientSide: false,
                    $"Dispensed {amount} test ALGO to {toAddress} on {ActiveNetwork}."),
                "Faucet dispense submitted.");
        }
        catch (Exception ex)
        {
            return Error<FaucetDispenseResult>("Algorand faucet failed.", ex);
        }
    }

    // ─── Token / Asset Lifecycle ───

    public override async Task<AZOAResult<string>> MintAsync(
        string tokenUri, RailAmount amount, string assetType, string walletAddress,
        SigningContext? signingContext = null, CancellationToken ct = default)
    {
        // D13/D15 edge: an ASA total is ulong on chain, so narrowing here is the chain's
        // own limit rather than an interface artefact — and it refuses instead of wrapping.
        if (NarrowToChainBaseUnits<string>(amount, "mint an ASA", out var total) is { } refusal)
            return refusal;

        if (string.IsNullOrWhiteSpace(walletAddress) || total == 0 || string.IsNullOrWhiteSpace(assetType))
            return Error<string>("Wallet address, positive amount, and asset type are required");

        // ASA-create is a platform/ASA-admin op (the platform is manager/reserve/
        // freeze/clawback of the minted asset). A null context defaults to the
        // platform signer; an explicit user context would be rejected at the
        // signer step (a user wallet cannot be the ASA admin here).
        return await CreateAsaCoreAsync(
            assetType, assetType.ToUpperInvariant()[..Math.Min(8, assetType.Length)],
            total, 0, walletAddress, walletAddress, walletAddress, walletAddress,
            walletAddress, signingContext ?? SigningContext.Platform, ct);
    }

    public override async Task<AZOAResult<string>> BurnAsync(
        string tokenId, RailAmount amount, string walletAddress,
        SigningContext? signingContext = null, CancellationToken ct = default)
    {
        // Burn = AssetDestroy (acfg with no params), signed by the asset manager.
        // The full supply must be held by the creator/manager for destroy to
        // succeed; the manager (platform) address is the signer — an ASA-admin op.
        // AssetDestroy carries no amount field, but an amount denominated in something
        // this chain cannot settle still means the caller has the wrong rail.
        if (RejectUnsettleableAmount<string>(amount, $"burn ASA {tokenId}") is { } refusal)
            return refusal;
        if (string.IsNullOrWhiteSpace(tokenId) || !ulong.TryParse(tokenId, out var assetIndex))
            return Error<string>("A numeric asset ID is required to burn an ASA");
        if (string.IsNullOrWhiteSpace(walletAddress) || !ValidateAddressFormat(walletAddress))
            return Error<string>("A valid manager (platform) address is required to burn an ASA");

        // AssetDestroy only succeeds when the creator holds EVERY unit. Prove both facts
        // against chain state before signing: a destroy attempted on outstanding supply is
        // rejected on chain, and reporting the attempt as a burn would claim value was
        // destroyed that still exists in other accounts.
        if (await RequirePlatformHoldsFullSupplyAsync(walletAddress, assetIndex, ct) is { } unproven)
            return unproven;

        return await BuildSignSubmitAsync(
            walletAddress,
            (paramsInfo, sender) => new AssetDestroyTransaction
            {
                Sender = sender,
                AssetIndex = assetIndex,
            },
            opLabel: $"burn ASA {tokenId}",
            signingContext: signingContext ?? SigningContext.Platform,
            ct: ct);
    }

    public override async Task<AZOAResult<string>> TransferAsync(
        string tokenId, string fromAddress, string toAddress, RailAmount amount,
        SigningContext? signingContext = null, CancellationToken ct = default)
    {
        // D13/D15 edge: an ASA AssetAmount is ulong on chain, so this narrowing is the
        // chain's own ceiling, not an interface artefact. It refuses rather than wraps.
        if (NarrowToChainBaseUnits<string>(amount, $"transfer ASA {tokenId}", out var baseUnits) is { } refusal)
            return refusal;
        if (string.IsNullOrWhiteSpace(tokenId) || !ulong.TryParse(tokenId, out var assetIndex))
            return Error<string>("A numeric asset ID is required to transfer an ASA");
        if (string.IsNullOrWhiteSpace(fromAddress) || !ValidateAddressFormat(fromAddress))
            return Error<string>("A valid sender address is required");
        if (string.IsNullOrWhiteSpace(toAddress) || !ValidateAddressFormat(toAddress))
            return Error<string>("A valid recipient address is required");
        if (baseUnits == 0)
            return Error<string>("Transfer amount must be positive");

        var receiver = new Address(toAddress);
        return await BuildSignSubmitAsync(
            fromAddress,
            (paramsInfo, sender) => new AssetTransferTransaction
            {
                Sender = sender,
                XferAsset = assetIndex,
                AssetReceiver = receiver,
                AssetAmount = baseUnits,
            },
            opLabel: $"transfer {baseUnits} of ASA {tokenId} to {toAddress}",
            // A transfer FROM a user wallet must sign with that user's key. A null
            // context defaults to the platform signer (the platform moving its own
            // asset, e.g. an allocation mint distributed from the platform reserve).
            signingContext: signingContext ?? SigningContext.Platform,
            ct: ct);
    }

    public override Task<AZOAResult<string>> ExchangeAsync(
        string sourceTokenId, string targetTokenId, string exchangeRate,
        string walletAddress, CancellationToken ct = default)
    {
        return Task.FromResult(Error<string>(
            "Exchange on Algorand requires DEX integration (Tinyman/Pact AMM). Not yet implemented."));
    }

    public override Task<AZOAResult<string>> SwapAsync(
        string tokenIn, string tokenOut, decimal amountIn, decimal minAmountOut,
        string walletAddress, CancellationToken ct = default)
    {
        return Task.FromResult(Error<string>(
            "Swap on Algorand requires DEX integration (Tinyman/Pact AMM). Not yet implemented."));
    }

    // ─── Query / Metadata ───

    public override async Task<AZOAResult<Dictionary<string, object>>> GetTokenMetadataAsync(
        string tokenId, CancellationToken ct = default)
    {
        try
        {
            var indexer = IndexerHttpClient;
            if (string.IsNullOrWhiteSpace(tokenId) || indexer == null)
                return Error<Dictionary<string, object>>("Token ID required and Indexer must be configured");

            if (!long.TryParse(tokenId, out var assetId))
                return Error<Dictionary<string, object>>($"Invalid asset ID: {tokenId}");

            var response = await indexer.GetFromJsonAsync<IndexerAssetResponse>(
                $"/v2/assets/{assetId}", cancellationToken: ct);

            if (response?.Asset == null)
                return Error<Dictionary<string, object>>("Asset not found");

            var asset = response?.Asset?.Params;
            var meta = new Dictionary<string, object>
            {
                ["chain"] = "Algorand",
                ["assetId"] = tokenId,
                ["name"] = asset?.Name ?? "Unknown",
                ["unitName"] = asset?.UnitName ?? "",
                ["totalSupply"] = asset?.Total.ToString() ?? "0",
                ["decimals"] = asset?.Decimals.ToString() ?? "0",
                ["creator"] = asset?.Creator ?? "",
                ["url"] = asset?.Url ?? "",
                ["isFrozen"] = asset?.DefaultFrozen ?? false,
                ["fetchedAt"] = DateTime.UtcNow
            };

            return Ok(meta, "Asset metadata retrieved");
        }
        catch (Exception ex)
        {
            return Error<Dictionary<string, object>>("Metadata fetch failed.", ex);
        }
    }

    public override async Task<AZOAResult<List<Dictionary<string, object>>>> GetTokensByOwnerAsync(
        string ownerAddress, CancellationToken ct = default)
    {
        try
        {
            var indexer = IndexerHttpClient;
            if (string.IsNullOrWhiteSpace(ownerAddress) || indexer == null)
                return Error<List<Dictionary<string, object>>>("Owner address required and Indexer must be configured");

            var response = await indexer.GetFromJsonAsync<IndexerAssetsListResponse>(
                $"/v2/accounts/{ownerAddress}/assets", cancellationToken: ct);

            var tokens = new List<Dictionary<string, object>>();
            if (response?.Assets != null)
            {
                foreach (var a in response.Assets)
                    tokens.Add(new Dictionary<string, object>
                    {
                        ["assetId"] = a.AssetId.ToString(),
                        ["amount"] = a.Amount.ToString(),
                        ["isFrozen"] = a.IsFrozen
                    });
            }

            return Ok(tokens, $"Retrieved {tokens.Count} ASAs for {ownerAddress}");
        }
        catch (Exception ex)
        {
            return Error<List<Dictionary<string, object>>>("Token fetch failed.", ex);
        }
    }

    public override async Task<AZOAResult<Dictionary<string, object>>> GetTransactionStatusAsync(
        string txHash, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(txHash))
                return Error<Dictionary<string, object>>("Transaction hash is required");

            // Algod only exposes pending-transaction status at
            // /v2/transactions/pending/{txid} (there is no /v2/transactions/{id}
            // route). Once a tx leaves the pending pool, fall back to the
            // Indexer's /v2/transactions/{txid} for the confirmed record.
            AlgodPendingTransactionInfo? pending = null;
            try
            {
                pending = await AlgodHttpClient.GetFromJsonAsync<AlgodPendingTransactionInfo>(
                    $"/v2/transactions/pending/{txHash}", cancellationToken: ct);
            }
            catch (HttpRequestException)
            {
                // Not in the pending pool (404) — fall through to the indexer.
            }

            if (pending != null)
            {
                var pendingStatus = new Dictionary<string, object>
                {
                    ["txHash"] = txHash,
                    ["chain"] = "Algorand",
                    ["confirmed"] = pending.ConfirmedRound > 0,
                    ["confirmedRound"] = pending.ConfirmedRound.ToString(),
                    ["fee"] = (pending.Txn?.Transaction?.Fee ?? 0).ToString(),
                    ["sender"] = pending.Txn?.Transaction?.Sender ?? "",
                    ["type"] = pending.Txn?.Transaction?.TxType ?? "unknown",
                    ["fetchedAt"] = DateTime.UtcNow
                };
                return Ok(pendingStatus, "Transaction status retrieved (algod pending pool)");
            }

            var indexer = IndexerHttpClient;
            if (indexer == null)
                return Error<Dictionary<string, object>>(
                    "Transaction not in algod pending pool and no Indexer is configured to look up confirmed transactions");

            var indexed = await indexer.GetFromJsonAsync<IndexerTransactionResponse>(
                $"/v2/transactions/{txHash}", cancellationToken: ct);

            var tx = indexed?.Transaction;
            var status = new Dictionary<string, object>
            {
                ["txHash"] = txHash,
                ["chain"] = "Algorand",
                ["confirmed"] = tx?.ConfirmedRound > 0,
                ["confirmedRound"] = (tx?.ConfirmedRound ?? 0).ToString(),
                ["fee"] = (tx?.Fee ?? 0).ToString(),
                ["sender"] = tx?.Sender ?? "",
                ["type"] = tx?.TxType ?? "unknown",
                ["fetchedAt"] = DateTime.UtcNow
            };

            return Ok(status, "Transaction status retrieved (indexer)");
        }
        catch (Exception ex)
        {
            return Error<Dictionary<string, object>>("Status fetch failed.", ex);
        }
    }



    public override async Task<AZOAResult<Dictionary<string, object>>> GetChainInfoAsync(
        CancellationToken ct = default)
    {
        try
        {
            var status = await AlgodHttpClient.GetFromJsonAsync<AlgodStatus>(
                "/v2/status", cancellationToken: ct);

            var genesis = await AlgodHttpClient.GetStringAsync("/genesis", cancellationToken: ct);

            var info = new Dictionary<string, object>
            {
                ["chain"] = "Algorand",
                ["network"] = ActiveNetwork.ToString(),
                ["lastRound"] = (status?.LastRound ?? 0).ToString(),
                ["lastVersion"] = status?.LastVersion ?? "",
                ["genesis"] = genesis[..Math.Min(80, genesis.Length)],
                ["time"] = DateTime.UtcNow
            };

            return Ok(info, "Chain info retrieved");
        }
        catch (Exception ex)
        {
            return Error<Dictionary<string, object>>("Chain info failed.", ex);
        }
    }

    // ─── Cross-Chain Bridge — IBridgeSourceLeg (source only, by design) ───
    //
    // Algorand implements IBridgeSourceLeg and deliberately NOT IBridgeTargetLeg. Lock and
    // release are real, broadcast, and proven below; no canonical platform-controlled wrapped
    // ASA lifecycle exists, so there is no wrapped mint or burn here to fake. Absence of the
    // target module IS the refusal. See Providers/Blockchain/Algorand/AGENTS.md.

    /// <summary>
    /// Real outbound-bridge lock: a platform-signed ASA transfer into the bridge vault
    /// (custodial-trusted mode). Broadcasts a real transaction and returns the on-chain tx id;
    /// a confirm-timeout returns the tx id with <see cref="BridgeLock.PendingConfirmation"/>
    /// set, never a fabricated settled Ok.
    /// </summary>
    /// <remarks>
    /// The vault must be opted into the ASA before it can receive it — proven here against
    /// chain state, not assumed, because a transfer to a non-opted-in vault is rejected on
    /// chain and recording it as a lock would strand the caller's value.
    /// </remarks>
    public async Task<AZOAResult<BridgeLock>> LockAsync(
        BridgeLockRequest request, CancellationToken ct = default)
    {
        if (NarrowToChainBaseUnits<BridgeLock>(
                request.Amount, $"lock ASA {request.TokenId} for bridging", out var baseUnits) is { } refusal)
            return refusal;
        if (string.IsNullOrWhiteSpace(request.TokenId) || !ulong.TryParse(request.TokenId, out var assetIndex))
            return Error<BridgeLock>("A numeric asset ID is required to lock an ASA for bridging");
        if (string.IsNullOrWhiteSpace(request.VaultAddress) || !ValidateAddressFormat(request.VaultAddress))
            return Error<BridgeLock>("A valid bridge vault address is required to lock an ASA");
        if (baseUnits == 0)
            return Error<BridgeLock>("Bridge lock amount must be positive");

        // Resolve the platform (custodial) signer address — the trusted bridge locks value the
        // platform custodies. A missing platform address fails CLOSED with a clear config error
        // rather than fabricating a lock.
        var platformAddress = ResolvePlatformAddress();
        if (string.IsNullOrWhiteSpace(platformAddress) || !ValidateAddressFormat(platformAddress))
            return Error<BridgeLock>(
                "Cannot lock for bridge: no valid platform signing address is configured "
                + "(set AZOA:Algorand:PlatformMnemonic / platform custody).");

        // Opt-in proof for the RECEIVING side of the lock. Algorand rejects an asset transfer
        // to an account that has not opted in; broadcasting anyway would burn a fee and, worse,
        // a caller could read the submitted tx id as evidence the value moved.
        if (await RequireOptedInAsync(
                request.VaultAddress, assetIndex, "bridge vault", ct) is { } vaultNotReady)
            return AsFailure<BridgeLock>(vaultNotReady);

        var vault = new Address(request.VaultAddress);
        _logger.LogInformation(
            "Bridge lock: {Amount} of ASA {TokenId} {From} → vault {Vault} (target {TargetChain}/{TargetRecipient})",
            baseUnits, request.TokenId, platformAddress, request.VaultAddress,
            request.TargetChain, request.TargetRecipient);

        var opLabel =
            $"lock {baseUnits} of ASA {request.TokenId} into bridge vault {request.VaultAddress} "
            + $"for {request.TargetChain}";

        var submitted = await BuildSignSubmitCoreAsync(
            platformAddress,
            (paramsInfo, sender) => new AssetTransferTransaction
            {
                Sender = sender,
                XferAsset = assetIndex,
                AssetReceiver = vault,
                AssetAmount = baseUnits,
            },
            opLabel,
            SigningContext.Platform,
            ct);

        if (submitted.IsError || submitted.Result is null)
            return Error<BridgeLock>(submitted.Message, submitted.Exception);

        var confirmed = submitted.Result;
        return Ok(
            new BridgeLock(
                confirmed.TxId,
                confirmed.PendingConfirmation,
                confirmed.PendingConfirmation
                    ? $"{OperationStatus.PendingConfirmationMarker}: Algorand {opLabel} (tx {confirmed.TxId}) "
                      + "submitted but not yet confirmed; reconcile against chain truth."
                    : $"Algorand {opLabel} confirmed in round {confirmed.ConfirmedRound}"),
            confirmed.PendingConfirmation
                ? $"{OperationStatus.PendingConfirmationMarker}: Algorand {opLabel} (tx {confirmed.TxId})"
                : $"Algorand {opLabel} confirmed in round {confirmed.ConfirmedRound}");
    }

    /// <summary>
    /// Real source release: moves previously locked ASA units out of the bridge vault back to a
    /// recipient. Three facts are PROVEN against chain state before anything is signed —
    /// the release signer controls the vault, the vault actually holds the units, and the
    /// recipient has opted in and is unfrozen. Any unprovable fact refuses; none is assumed.
    /// </summary>
    public async Task<AZOAResult<string>> ReleaseAsync(
        BridgeReleaseRequest request, CancellationToken ct = default)
    {
        if (NarrowToChainBaseUnits<string>(
                request.Amount, $"release ASA {request.TokenId} from the bridge vault", out var baseUnits) is { } refusal)
            return refusal;
        if (string.IsNullOrWhiteSpace(request.TokenId) || !ulong.TryParse(request.TokenId, out var assetIndex))
            return Error<string>("A numeric asset ID is required to release an ASA from the bridge vault");
        if (string.IsNullOrWhiteSpace(request.VaultAddress) || !ValidateAddressFormat(request.VaultAddress))
            return Error<string>("A valid bridge vault address is required to release an ASA");
        if (string.IsNullOrWhiteSpace(request.RecipientAddress) || !ValidateAddressFormat(request.RecipientAddress))
            return Error<string>("A valid recipient address is required to release an ASA");
        if (baseUnits == 0)
            return Error<string>("Bridge release amount must be positive");

        // ── Proof 1: the release signer controls the vault. ──
        if (await RequireVaultControlledByReleaseSignerAsync(request.VaultAddress, ct) is { } notControlled)
            return notControlled;

        // ── Proof 2: the vault actually holds the units being released. ──
        var vaultHolding = await ReadAssetHoldingAsync(request.VaultAddress, assetIndex, ct);
        if (vaultHolding.IsError)
            return Error<string>(
                $"Cannot release ASA {request.TokenId}: the bridge vault holding could not be read "
                + $"({vaultHolding.Message}). Refusing to claim locked source value was released.");
        if (vaultHolding.Result is not { } vaultUnits)
            return Error<string>(
                $"Cannot release ASA {request.TokenId}: the bridge vault {request.VaultAddress} is not "
                + "opted into this asset, so it holds none of it. Refusing to claim locked source value "
                + "was released.");
        if (vaultUnits.Amount < baseUnits)
            return Error<string>(
                $"Cannot release ASA {request.TokenId}: the bridge vault holds {vaultUnits.Amount} units "
                + $"but {baseUnits} were requested. Refusing to submit a release the vault cannot cover.");
        if (vaultUnits.IsFrozen)
            return Error<string>(
                $"Cannot release ASA {request.TokenId}: the bridge vault holding is frozen, so the release "
                + "would be rejected on chain. Refusing to claim locked source value was released.");

        // ── Proof 3: the recipient can actually receive the asset. ──
        if (await RequireOptedInAsync(
                request.RecipientAddress, assetIndex, "release recipient", ct) is { } recipientNotReady)
            return recipientNotReady;

        var recipient = new Address(request.RecipientAddress);
        _logger.LogInformation(
            "Bridge release: {Amount} of ASA {TokenId} vault {Vault} → {Recipient}",
            baseUnits, request.TokenId, request.VaultAddress, request.RecipientAddress);

        return await BuildSignSubmitAsync(
            request.VaultAddress,
            (paramsInfo, sender) => new AssetTransferTransaction
            {
                Sender = sender,
                XferAsset = assetIndex,
                AssetReceiver = recipient,
                AssetAmount = baseUnits,
            },
            opLabel:
                $"release {baseUnits} of ASA {request.TokenId} from bridge vault {request.VaultAddress} "
                + $"to {request.RecipientAddress}",
            signingContext: SigningContext.Platform,
            ct: ct);
    }

    // ─── Bridge proofs (chain state is the authority; an unreadable fact refuses) ───

    /// <summary>
    /// Proves the account that will sign the release is the account that controls the vault.
    /// The vault must BE the platform signing account and must not be rekeyed away from it:
    /// a rekeyed vault is signed by a different key than this provider holds, and a
    /// same-address assumption there would broadcast an unauthorised transaction.
    /// Returns null when proven; otherwise the refusal.
    /// </summary>
    private async Task<AZOAResult<string>?> RequireVaultControlledByReleaseSignerAsync(
        string vaultAddress, CancellationToken ct)
    {
        var platformAddress = ResolvePlatformAddress();
        if (string.IsNullOrWhiteSpace(platformAddress) || !ValidateAddressFormat(platformAddress))
            return Error<string>(
                "Cannot release from the bridge vault: no valid platform signing address is configured "
                + "(set AZOA:Algorand:PlatformMnemonic / platform custody).");

        if (!string.Equals(vaultAddress, platformAddress, StringComparison.Ordinal))
            return Error<string>(
                $"Cannot release from bridge vault {vaultAddress}: it is not the platform signing account "
                + $"({platformAddress}), so this provider cannot prove it controls the vault. Refusing to "
                + "claim locked source value was released.");

        AlgodAccountInfo? account;
        try
        {
            account = await ExecuteWithRetryAsync(
                async () => await AlgodHttpClient.GetFromJsonAsync<AlgodAccountInfo>(
                    $"/v2/accounts/{vaultAddress}", cancellationToken: ct),
                ct: ct,
                safety: RetrySafety.Idempotent);
        }
        catch (Exception ex)
        {
            return Error<string>(
                $"Cannot release from bridge vault {vaultAddress}: its control could not be read from the "
                + "network. Refusing to release on an unproven vault.", ex);
        }

        if (account is null)
            return Error<string>(
                $"Cannot release from bridge vault {vaultAddress}: the account was not found on "
                + $"{ActiveNetwork}. Refusing to release on an unproven vault.");

        // An auth-addr means the account was rekeyed: its authorised signer is now a DIFFERENT
        // key. The platform mnemonic would produce a signature the network rejects, and any
        // "same address" reasoning would be false.
        if (!string.IsNullOrWhiteSpace(account.AuthAddress)
            && !string.Equals(account.AuthAddress, platformAddress, StringComparison.Ordinal))
        {
            return Error<string>(
                $"Cannot release from bridge vault {vaultAddress}: it is rekeyed to {account.AuthAddress}, "
                + "which is not the platform signing key. Refusing to release on an unproven vault.");
        }

        return null;
    }

    /// <summary>
    /// Proves <paramref name="address"/> can actually receive <paramref name="assetIndex"/>:
    /// opted in and not frozen. Algorand rejects a transfer to a non-opted-in account, so
    /// treating the attempt as success would be value loss. Returns null when proven.
    /// </summary>
    private async Task<AZOAResult<string>?> RequireOptedInAsync(
        string address, ulong assetIndex, string role, CancellationToken ct)
    {
        var holding = await ReadAssetHoldingAsync(address, assetIndex, ct);
        if (holding.IsError)
            return Error<string>(
                $"Cannot prove the {role} {address} is opted into ASA {assetIndex} "
                + $"({holding.Message}). Refusing to submit a transfer that the chain may reject.");

        if (holding.Result is null)
            return Error<string>(
                $"The {role} {address} has not opted into ASA {assetIndex}. Algorand rejects a transfer "
                + "to an account that has not opted in, and the account must sign its own opt-in — the "
                + "platform cannot do it on its behalf. Refusing to submit a transfer that cannot land.");

        if (holding.Result.IsFrozen)
            return Error<string>(
                $"The {role} {address} holding of ASA {assetIndex} is frozen, so the transfer would be "
                + "rejected on chain. Refusing to submit a transfer that cannot land.");

        return null;
    }

    /// <summary>
    /// Proves the platform is the asset creator AND holds every single unit — the exact
    /// precondition Algorand enforces for AssetDestroy. Verified against chain state so a
    /// destroy is never attempted (or reported) on supply the platform does not own.
    /// Returns null when proven.
    /// </summary>
    private async Task<AZOAResult<string>?> RequirePlatformHoldsFullSupplyAsync(
        string managerAddress, ulong assetIndex, CancellationToken ct)
    {
        AlgodAssetResponse? asset;
        try
        {
            asset = await ExecuteWithRetryAsync(
                async () => await AlgodHttpClient.GetFromJsonAsync<AlgodAssetResponse>(
                    $"/v2/assets/{assetIndex}", cancellationToken: ct),
                ct: ct,
                safety: RetrySafety.Idempotent);
        }
        catch (Exception ex)
        {
            return Error<string>(
                $"Cannot destroy ASA {assetIndex}: its on-chain parameters could not be read. "
                + "Refusing to destroy supply whose ownership is unproven.", ex);
        }

        if (asset?.Params is not { } assetParams)
            return Error<string>(
                $"Cannot destroy ASA {assetIndex}: the asset was not found on {ActiveNetwork}. "
                + "Refusing to report a destroy of supply that does not exist.");

        if (!string.Equals(assetParams.Creator, managerAddress, StringComparison.Ordinal))
            return Error<string>(
                $"Cannot destroy ASA {assetIndex}: it was created by {assetParams.Creator ?? "an unknown account"}, "
                + $"not by {managerAddress}. Algorand only allows the creator to destroy an asset — refusing "
                + "to attempt a destroy that is not ours to make.");

        var holding = await ReadAssetHoldingAsync(managerAddress, assetIndex, ct);
        if (holding.IsError)
            return Error<string>(
                $"Cannot destroy ASA {assetIndex}: the creator holding could not be read "
                + $"({holding.Message}). Refusing to destroy supply whose ownership is unproven.");

        var heldUnits = holding.Result?.Amount ?? 0UL;
        if (heldUnits != assetParams.Total)
            return Error<string>(
                $"Cannot destroy ASA {assetIndex}: the creator holds {heldUnits} of {assetParams.Total} units, "
                + "so units are still outstanding in other accounts. Algorand only allows a destroy when the "
                + "creator holds the FULL supply — refusing to attempt a destroy that cannot succeed.");

        return null;
    }

    /// <summary>
    /// Reads one account's holding of one ASA from Algod (the settlement authority, not the
    /// lagging Indexer). <c>Ok(null)</c> means "definitively not opted in"; an error means the
    /// fact could not be established and callers must fail closed rather than assume either way.
    /// </summary>
    private async Task<AZOAResult<AlgodAssetHolding?>> ReadAssetHoldingAsync(
        string address, ulong assetIndex, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(address) || !ValidateAddressFormat(address))
            return Error<AlgodAssetHolding?>($"'{address}' is not a valid Algorand address");

        try
        {
            var account = await ExecuteWithRetryAsync(
                async () => await AlgodHttpClient.GetFromJsonAsync<AlgodAccountInfo>(
                    $"/v2/accounts/{address}", cancellationToken: ct),
                ct: ct,
                safety: RetrySafety.Idempotent);

            if (account is null)
                return Error<AlgodAssetHolding?>($"account {address} was not found on {ActiveNetwork}");

            var holding = account.Assets?.FirstOrDefault(
                item => item.AssetId >= 0 && (ulong)item.AssetId == assetIndex);
            return Ok<AlgodAssetHolding?>(holding, holding is null ? "not opted in" : "holding read");
        }
        catch (Exception ex)
        {
            return Error<AlgodAssetHolding?>("account read failed.", ex);
        }
    }

    /// <summary>Re-types a refusal so a proof written against one result type can refuse another.</summary>
    private static AZOAResult<T> AsFailure<T>(AZOAResult<string> refusal)
        => new() { IsError = true, Message = refusal.Message, Exception = refusal.Exception };

    // ─── IAlgorandASAModule ───

    /// <summary>
    /// OI-26: <paramref name="total"/> is the rail's own uint64 supply field. It is passed
    /// through unchanged — there is no narrowing left on this path to truncate a genesis.
    /// </summary>
    public async Task<AZOAResult<string>> CreateASAAsync(
        string name, string unitName, ulong total, int decimals,
        string managerAddress, string reserveAddress, string freezeAddress,
        string clawbackAddress, string walletAddress, CancellationToken ct = default)
    {
        // ASA-create is a platform/ASA-admin op, so it signs with the platform key.
        return await CreateAsaCoreAsync(
            name, unitName, total, decimals,
            managerAddress, reserveAddress, freezeAddress, clawbackAddress,
            walletAddress, SigningContext.Platform, ct);
    }

    public async Task<AZOAResult<string>> CreateASAAsync(
        string name, string unitName, ulong total, int decimals,
        string managerAddress, string reserveAddress, string freezeAddress,
        string clawbackAddress, string walletAddress, SigningContext signingContext, CancellationToken ct = default)
    {
        // tenant-consent-delegation AC4b: platform-signed, but the caller-supplied
        // context may carry an acting tenant so the custody seam runs the live
        // consent check before decrypt (a tenant-driven FungibleTokenCreate).
        return await CreateAsaCoreAsync(
            name, unitName, total, decimals,
            managerAddress, reserveAddress, freezeAddress, clawbackAddress,
            walletAddress, signingContext, ct);
    }

    /// <summary>
    /// Shared ASA-create implementation that carries the resolved
    /// <see cref="SigningContext"/> through to the signer (value-path-wiring C1).
    /// </summary>
    private async Task<AZOAResult<string>> CreateAsaCoreAsync(
        string name, string unitName, ulong total, int decimals,
        string managerAddress, string reserveAddress, string freezeAddress,
        string clawbackAddress, string walletAddress, SigningContext signingContext,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(walletAddress) || !ValidateAddressFormat(walletAddress))
            return Error<string>("A valid creator (wallet) address is required to create an ASA");
        if (total == 0)
            return Error<string>("ASA total supply must be positive");
        if (decimals < 0)
            return Error<string>("ASA decimals must be non-negative");

        var assetParams = BuildAssetParams(
            name, unitName, total, (ulong)decimals, defaultFrozen: false,
            managerAddress, reserveAddress, freezeAddress, clawbackAddress,
            url: null, metadataHash: null);

        return await CreateAsaWithParamsAsync(walletAddress, assetParams, $"create ASA '{name}'", signingContext, ct);
    }

    /// <summary>
    /// Soulbound-ASA mint primitive (signing-core-keystone Phase 3): a
    /// non-transferable, non-divisible single-supply ASA with the platform set as
    /// manager/freeze/clawback (total=1, decimals=0, defaultFrozen=true). FULLY
    /// PARAMETERIZED — the caller supplies name/unitName/url/metadata and the
    /// platform admin address; this method hardcodes NO brand, label, or URL. The
    /// credential domain semantics stay in the caller; AZOA provides the on-chain
    /// soulbound primitive only.
    /// <para>Revocation is live: <see cref="ClawbackAssetAsync"/> exercises the clawback
    /// authority stamped below (D19). Mint and revoke are two halves of one primitive —
    /// changing <c>clawbackAddress</c> here without changing the signer the revoke path
    /// resolves would silently make every credential unrevocable.</para>
    /// </summary>
    public async Task<AZOAResult<string>> CreateSoulboundAsaAsync(
        string name, string unitName, string platformAddress,
        string? url = null, byte[]? metadataHash = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(platformAddress) || !ValidateAddressFormat(platformAddress))
            return Error<string>("A valid platform admin address is required for a soulbound ASA");

        // total=1, decimals=0, defaultFrozen=true ⇒ non-divisible, non-transferable
        // until the freeze admin (platform) explicitly unfreezes. Platform holds all
        // four admin roles, which is what makes ClawbackAssetAsync (D19) able to
        // revoke this credential later without the holder's signature.
        var assetParams = BuildAssetParams(
            name, unitName, total: 1, decimals: 0, defaultFrozen: true,
            managerAddress: platformAddress, reserveAddress: platformAddress,
            freezeAddress: platformAddress, clawbackAddress: platformAddress,
            url: url, metadataHash: metadataHash);

        return await CreateAsaWithParamsAsync(
            platformAddress, assetParams, $"create soulbound ASA '{name}'", SigningContext.Platform, ct);
    }

    public async Task<AZOAResult<bool>> OptInAsync(
        string assetId, string walletAddress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(assetId) || !ulong.TryParse(assetId, out var assetIndex))
            return new AZOAResult<bool> { IsError = true, Result = false, Message = "A numeric asset ID is required to opt in" };
        if (string.IsNullOrWhiteSpace(walletAddress) || !ValidateAddressFormat(walletAddress))
            return new AZOAResult<bool> { IsError = true, Result = false, Message = "A valid wallet address is required to opt in" };

        // Opt-in = a 0-amount AssetTransfer to self. Opt-in of the platform
        // account is an ASA-admin op signed by the platform key.
        var result = await BuildSignSubmitAsync(
            walletAddress,
            (paramsInfo, sender) => new AssetAcceptTransaction
            {
                Sender = sender,
                XferAsset = assetIndex,
                AssetReceiver = sender,
            },
            opLabel: $"opt-in to ASA {assetId}",
            signingContext: SigningContext.Platform,
            ct: ct);

        return result.IsError
            ? new AZOAResult<bool> { IsError = true, Result = false, Message = result.Message, Exception = result.Exception }
            : Ok(true, result.Message);
    }

    public async Task<AZOAResult<string>> GetAssetHoldingAsync(
        string assetId, string address, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(assetId) || string.IsNullOrWhiteSpace(address))
            return Error<string>("Asset ID and address are required");

        var balanceResult = await GetBalanceAsync(address, assetId, ct);
        return balanceResult.IsError
            ? Error<string>($"Asset holding fetch failed: {balanceResult.Message}")
            : Ok(balanceResult.Result ?? "0", balanceResult.Message);
    }

    // ─── IRecipientPreparationModule (W3.3 custodial recipient preparation) ───

    /// <summary>Base account minimum this chain enforces, in native base units.</summary>
    private const ulong AccountMinimumBaseUnits = 100_000;

    /// <summary>Additional account minimum each accepted asset costs, in native base units.</summary>
    private const ulong PerAssetMinimumBaseUnits = 100_000;

    /// <summary>
    /// Headroom advanced with the account minimum so the recipient can pay for its own
    /// acceptance even if the network's flat fee has moved since the readiness read. Two
    /// flat fees; the recipient keeps the remainder.
    /// </summary>
    private const ulong AcceptanceHeadroomBaseUnits = 2_000;

    /// <inheritdoc />
    public bool SupportsRecipientPreparation => true;

    /// <inheritdoc />
    /// <remarks>
    /// Reads the recipient's real state rather than assuming it. A fresh custodial
    /// account holds nothing and has accepted nothing, so the first delivery to it is
    /// rejected outright unless it has both accepted the asset and been funded up to the
    /// account minimum that acceptance raises.
    /// </remarks>
    public async Task<AZOAResult<RecipientAssetReadiness>> GetRecipientAssetReadinessAsync(
        string assetId, string recipientAddress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(assetId) || !ulong.TryParse(
                assetId, NumberStyles.None, CultureInfo.InvariantCulture, out var assetIndex)
            || assetIndex == 0)
        {
            return Error<RecipientAssetReadiness>("A numeric asset ID is required to read recipient readiness");
        }
        if (string.IsNullOrWhiteSpace(recipientAddress) || !ValidateAddressFormat(recipientAddress))
            return Error<RecipientAssetReadiness>("A valid recipient address is required to read recipient readiness");

        AlgodAccountInfo? account;
        try
        {
            account = await ExecuteWithRetryAsync(
                async () => await AlgodHttpClient.GetFromJsonAsync<AlgodAccountInfo>(
                    $"/v2/accounts/{recipientAddress}", cancellationToken: ct),
                ct: ct,
                safety: RetrySafety.Idempotent);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Error<RecipientAssetReadiness>(
                "recipient account read failed.", ex);
        }

        if (account is null)
        {
            return Error<RecipientAssetReadiness>(
                $"recipient account {recipientAddress} was not found on {ActiveNetwork}");
        }

        var holding = account.Assets?.FirstOrDefault(
            item => item.AssetId >= 0 && (ulong)item.AssetId == assetIndex);
        if (holding is not null)
        {
            // Already accepted. A frozen holding can hold but cannot move, which is a
            // different refusal from "not ready" and must not be papered over as one.
            return Ok(new RecipientAssetReadiness(
                CanReceive: true, IsBlocked: holding.IsFrozen, ShortfallBaseUnits: "0"));
        }

        // Algod reports the account's CURRENT minimum; accepting one more asset raises it.
        var currentMinimum = account.MinBalance > 0
            ? (ulong)account.MinBalance
            : AccountMinimumBaseUnits;
        var required = checked(currentMinimum + PerAssetMinimumBaseUnits + AcceptanceHeadroomBaseUnits);
        var held = account.Amount > 0 ? (ulong)account.Amount : 0UL;
        var shortfall = required > held ? required - held : 0UL;

        return Ok(new RecipientAssetReadiness(
            CanReceive: false,
            IsBlocked: false,
            ShortfallBaseUnits: shortfall.ToString(CultureInfo.InvariantCulture)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// One group, two legs, TWO signers: the fee payer advances the account minimum and
    /// the recipient authorises its own acceptance. Grouping them is the whole point — a
    /// funded-but-unaccepted account strands the fee payer's advance, and an
    /// accepted-but-unfunded account is rejected outright by the chain.
    /// </remarks>
    public async Task<AZOAResult<RecipientPreparationReceipt>> PrepareRecipientForAssetAsync(
        RecipientPreparationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        if (_signerFactory is null)
            return Error<RecipientPreparationReceipt>(
                "Cannot prepare a recipient: no transaction signer is configured for Algorand.");
        if (string.IsNullOrWhiteSpace(request.AssetId) || !ulong.TryParse(
                request.AssetId, NumberStyles.None, CultureInfo.InvariantCulture, out var assetIndex)
            || assetIndex == 0)
        {
            return Error<RecipientPreparationReceipt>("A numeric asset ID is required to prepare a recipient");
        }
        if (!ValidateAddressFormat(request.RecipientAddress) || !ValidateAddressFormat(request.FeePayerAddress))
            return Error<RecipientPreparationReceipt>("Valid recipient and fee-payer addresses are required");
        if (!ulong.TryParse(request.FundingBaseUnits, NumberStyles.None,
                CultureInfo.InvariantCulture, out var fundingBaseUnits))
        {
            return Error<RecipientPreparationReceipt>(
                "Recipient funding must be a non-negative integer base-unit amount");
        }

        // The recipient's acceptance is signed with the recipient's own key. A platform
        // context here would mean the node accepted on the person's behalf, which this
        // chain does not permit and the node must never claim.
        if (!request.RecipientSigningContext.IsResolvableUserContext)
        {
            return Error<RecipientPreparationReceipt>(
                "Recipient preparation requires the recipient's own resolvable signing context.");
        }

        var opLabel = $"prepare recipient {request.RecipientAddress} for ASA {request.AssetId}";

        AlgodSuggestedParams paramsInfo;
        try
        {
            var fetched = await ExecuteWithRetryAsync(
                async () => await AlgodHttpClient.GetFromJsonAsync<AlgodSuggestedParams>(
                    "/v2/transactions/params", cancellationToken: ct),
                ct: ct,
                safety: RetrySafety.Idempotent);
            if (fetched is null)
                return Error<RecipientPreparationReceipt>($"Algod returned no suggested params to {opLabel}.");
            paramsInfo = fetched;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Error<RecipientPreparationReceipt>(
                $"Failed to fetch suggested params to {opLabel}.", ex);
        }

        var recipient = new Address(request.RecipientAddress);
        var legs = new List<Transaction>(2);
        var legContexts = new List<SigningContext>(2);

        if (fundingBaseUnits > 0)
        {
            legs.Add(new PaymentTransaction
            {
                Sender = new Address(request.FeePayerAddress),
                Receiver = recipient,
                Amount = fundingBaseUnits,
            });
            legContexts.Add(request.FeePayerSigningContext);
        }

        legs.Add(new AssetAcceptTransaction
        {
            Sender = recipient,
            XferAsset = assetIndex,
            AssetReceiver = recipient,
        });
        legContexts.Add(request.RecipientSigningContext);
        var acceptanceIndex = legs.Count - 1;

        var transactions = legs.ToArray();
        foreach (var transaction in transactions)
            ApplySuggestedParams(transaction, paramsInfo);

        // A group id is only meaningful across two or more legs. When the recipient owes
        // nothing there is a single acceptance transaction and grouping it with itself
        // would add a constraint with nothing to bind.
        string? groupId = null;
        if (transactions.Length > 1)
        {
            TxGroup.AssignGroupID(transactions);
            var group = transactions[0].Group;
            if (group is null || transactions.Any(leg => leg.Group is null || !leg.Group.Equals(group)))
            {
                return Error<RecipientPreparationReceipt>(
                    $"Algorand group-id assignment did not bind every leg of the {opLabel} group.");
            }

            groupId = group.ToString();
            if (string.IsNullOrWhiteSpace(groupId))
            {
                return Error<RecipientPreparationReceipt>(
                    "Algorand group-id assignment returned no group identifier.");
            }
        }

        var acceptanceTxId = transactions[acceptanceIndex].TxID();
        groupId ??= acceptanceTxId;

        var signed = await SignGroupWithMultipleSignersAsync(transactions, legContexts, opLabel, ct);
        if (signed.IsError || signed.Result is null)
            return Error<RecipientPreparationReceipt>($"Signing failed to {opLabel}: {signed.Message}", signed.Exception);

        try
        {
            var payload = JoinSignedTransactions(signed.Result);
            await ExecuteWithRetryAsync(
                async () =>
                {
                    using var content = new ByteArrayContent(payload);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/x-binary");
                    var response = await AlgodHttpClient.PostAsync("/v2/transactions", content, ct);
                    response.EnsureSuccessStatusCode();
                },
                ct: ct,
                safety: RetrySafety.Broadcast);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Error<RecipientPreparationReceipt>(
                $"Recipient preparation broadcast was not acknowledged to {opLabel}; reconcile against "
                + "chain truth before re-sending.", ex);
        }

        // Confirm on the acceptance leg: a group lands whole, so acceptance confirming
        // proves the funding leg landed with it.
        var confirmation = await WaitForConfirmationAsync(acceptanceTxId, opLabel, ct);
        if (confirmation.IsError || confirmation.Result is null)
            return Error<RecipientPreparationReceipt>(confirmation.Message, confirmation.Exception);

        var receipt = new RecipientPreparationReceipt(
            groupId,
            acceptanceTxId,
            confirmation.Result.PendingConfirmation,
            fundingBaseUnits.ToString(CultureInfo.InvariantCulture));

        return Ok(receipt, confirmation.Result.PendingConfirmation
            ? $"{OperationStatus.PendingConfirmationMarker}: Algorand {opLabel} submitted but not yet "
              + "confirmed; reconcile against chain truth."
            : $"Algorand {opLabel} confirmed in round {confirmation.Result.ConfirmedRound}");
    }

    /// <summary>
    /// Signs one group whose legs do NOT share a signer. Legs are grouped by signing
    /// context so each key is decrypted once, and every leg is checked against the address
    /// its resolved key actually derives — a mismatch refuses rather than broadcasting a
    /// transaction the chain would reject or, worse, one signed by the wrong account.
    /// </summary>
    private async Task<AZOAResult<byte[][]>> SignGroupWithMultipleSignersAsync(
        Transaction[] transactions,
        IReadOnlyList<SigningContext> legSigningContexts,
        string opLabel,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (transactions.Length != legSigningContexts.Count)
            return ErrorT<byte[][]>($"Cannot {opLabel}: every group leg needs exactly one signing context.");

        var signed = new byte[transactions.Length][];
        var assignments = legSigningContexts
            .Select((context, index) => (context, index))
            .GroupBy(pair => pair.context);

        foreach (var assignment in assignments)
        {
            var indexes = assignment.Select(pair => pair.index).ToArray();
            var legResult = await SignViaCustodyAsync<byte[][]>(
                opLabel,
                assignment.Key,
                keyBytes =>
                {
                    using var material = new SigningKeyMaterial(keyBytes);
                    var signingAddress = new AlgoAccount(keyBytes).Address.EncodeAsString();
                    var signer = _signerFactory!.GetSigner(ChainType);
                    var legs = new byte[indexes.Length][];

                    for (var position = 0; position < indexes.Length; position++)
                    {
                        var transaction = transactions[indexes[position]];
                        if (!string.Equals(
                                transaction.Sender.EncodeAsString(), signingAddress, StringComparison.Ordinal))
                        {
                            return Task.FromResult(new AZOAResult<byte[][]>
                            {
                                IsError = true,
                                Message =
                                    "A group leg's sender does not match the key resolved to sign it; "
                                    + "rekeyed and multisig senders are not supported.",
                            });
                        }

                        var leg = signer.Sign(Encoder.EncodeToMsgPackOrdered(transaction), material);
                        if (leg.IsError || leg.Result is null)
                        {
                            return Task.FromResult(new AZOAResult<byte[][]>
                            {
                                IsError = true,
                                Message = leg.Message,
                                Exception = leg.Exception,
                            });
                        }

                        legs[position] = leg.Result;
                    }

                    return Task.FromResult(new AZOAResult<byte[][]> { Result = legs });
                });

            if (legResult.IsError || legResult.Result is null)
                return ErrorT<byte[][]>(legResult.Message, legResult.Exception);

            for (var position = 0; position < indexes.Length; position++)
                signed[indexes[position]] = legResult.Result[position];
        }

        return Ok(signed);
    }

    /// <summary>
    /// Concatenates an N-leg signed group into one broadcast payload. Distinct from
    /// <c>JoinSignedGroup</c>, whose exactly-two-legs invariant is part of the two-leg
    /// treasury settlement contract and must not be relaxed.
    /// </summary>
    private static byte[] JoinSignedTransactions(IReadOnlyList<byte[]> signedLegs)
    {
        if (signedLegs.Count == 0)
            throw new InvalidOperationException("A signed Algorand group requires at least one leg.");

        var length = 0;
        foreach (var leg in signedLegs)
        {
            if (leg is null || leg.Length == 0)
                throw new InvalidOperationException("A signed Algorand group leg cannot be empty.");
            length = checked(length + leg.Length);
        }

        var payload = new byte[length];
        var offset = 0;
        foreach (var leg in signedLegs)
        {
            Buffer.BlockCopy(leg, 0, payload, offset, leg.Length);
            offset += leg.Length;
        }

        return payload;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The only path here that moves value out of an account which did not sign, so
    /// every precondition is PROVEN against the node before a byte is signed. It is
    /// built as an <c>AssetClawbackTransaction</c> (not an <c>AssetTransferTransaction</c>
    /// — in this SDK only the clawback type declares <c>AssetSender</c>), signed by the
    /// asset's clawback authority.
    /// </remarks>
    public async Task<AZOAResult<string>> ClawbackAssetAsync(
        string assetId,
        string holderAddress,
        string recipientAddress,
        RailAmount amount,
        SigningContext signingContext,
        string? clawbackAddress = null,
        CancellationToken ct = default)
    {
        var opLabel = $"revoke ASA {assetId} from {holderAddress}";

        if (string.IsNullOrWhiteSpace(assetId) || !ulong.TryParse(assetId, out var assetIndex))
            return Error<string>("A numeric asset ID is required to revoke a credential");
        if (string.IsNullOrWhiteSpace(holderAddress) || !ValidateAddressFormat(holderAddress))
            return Error<string>("A valid holder address is required to revoke a credential");
        if (string.IsNullOrWhiteSpace(recipientAddress) || !ValidateAddressFormat(recipientAddress))
            return Error<string>("A valid destination address is required to revoke a credential");

        // ASA amounts are ulong on chain; refuse rather than wrap (D13/D15 edge).
        if (NarrowToChainBaseUnits<string>(amount, opLabel, out var baseUnits) is { } refusal)
            return refusal;
        if (baseUnits == 0)
            return Error<string>("Revocation amount must be positive");

        // The signer is the clawback authority. Null ⇒ the configured platform account,
        // which is what CreateSoulboundAsaAsync stamps as the clawback address. A missing
        // platform address fails CLOSED: we never guess at who may claw an asset back.
        var signerAddress = string.IsNullOrWhiteSpace(clawbackAddress)
            ? ResolvePlatformAddress()
            : clawbackAddress.Trim();
        if (string.IsNullOrWhiteSpace(signerAddress) || !ValidateAddressFormat(signerAddress))
            return Error<string>(
                $"Cannot {opLabel}: no clawback authority address could be resolved "
                + "(no platform address is configured). Refusing to attempt a revocation "
                + "whose signing authority is unknown.");

        // Proof 1 — the asset exists AND its on-chain clawback address is EXACTLY the
        // account about to sign. Without this the node would reject the transaction and
        // a caller could be told a credential was revoked when nothing was authorised.
        if (await RequireClawbackAuthorityAsync(signerAddress!, assetIndex, ct) is { } notAuthority)
            return notAuthority;

        // Proof 2 — the holder actually holds the units. Note this deliberately does NOT
        // require an unfrozen holding: soulbound ASAs are minted defaultFrozen, and
        // clawback is precisely the operation Algorand still permits on a frozen holding.
        if (await RequireClawbackableHoldingAsync(holderAddress, assetIndex, baseUnits, ct) is { } noHolding)
            return noHolding;

        // Proof 3 — the destination can actually receive it, PROVEN against the node.
        // Deliberately NOT RequireOptedInAsync: that proof refuses a FROZEN holding, which
        // is the transfer precondition, not the clawback one. Every soulbound credential is
        // minted defaultFrozen (see CreateSoulboundAsaAsync), so the issuer's own holding is
        // frozen too and the transfer-shaped proof made every revocation refuse itself.
        // Clawback is exactly the movement Algorand still permits on a frozen holding — at
        // both ends — so the frozen check is dropped and ONLY the frozen check: opt-in is
        // still proven from Algod, never assumed.
        if (await RequireClawbackDestinationAsync(recipientAddress, assetIndex, ct) is { } noDestination)
            return noDestination;

        var assetSender = new Address(holderAddress);
        var receiver = new Address(recipientAddress);

        return await BuildSignSubmitAsync(
            signerAddress!,
            (paramsInfo, sender) => new AssetClawbackTransaction
            {
                // Sender = the clawback authority (who signs); AssetSender = the account
                // the units actually leave. Swapping these would sign a plain self-transfer.
                Sender = sender,
                XferAsset = assetIndex,
                AssetSender = assetSender,
                AssetReceiver = receiver,
                AssetAmount = baseUnits,
            },
            opLabel: opLabel,
            signingContext: signingContext,
            ct: ct);
    }

    /// <summary>
    /// Proves <paramref name="signerAddress"/> is the ASA's registered clawback address.
    /// Returns null when proven; a refusal otherwise. Compared with
    /// <see cref="StringComparison.Ordinal"/> — Algorand addresses are case-sensitive
    /// base32 and a loose comparison here would be an authority bypass.
    /// </summary>
    private async Task<AZOAResult<string>?> RequireClawbackAuthorityAsync(
        string signerAddress, ulong assetIndex, CancellationToken ct)
    {
        AlgodAssetResponse? asset;
        try
        {
            asset = await ExecuteWithRetryAsync(
                async () => await AlgodHttpClient.GetFromJsonAsync<AlgodAssetResponse>(
                    $"/v2/assets/{assetIndex}", cancellationToken: ct),
                ct: ct,
                safety: RetrySafety.Idempotent);
        }
        catch (Exception ex)
        {
            return Error<string>(
                $"Cannot revoke ASA {assetIndex}: its on-chain parameters could not be read. "
                + "Refusing to claw back an asset whose clawback authority is unproven.", ex);
        }

        if (asset?.Params is not { } assetParams)
            return Error<string>(
                $"Cannot revoke ASA {assetIndex}: the asset was not found on {ActiveNetwork}. "
                + "Refusing to report a revocation of a credential that does not exist.");

        if (string.IsNullOrWhiteSpace(assetParams.Clawback))
            return Error<string>(
                $"Cannot revoke ASA {assetIndex}: it has no clawback address, so the asset is "
                + "permanently non-revocable on chain. Refusing to attempt a revocation that cannot land.");

        if (!string.Equals(assetParams.Clawback, signerAddress, StringComparison.Ordinal))
            return Error<string>(
                $"Cannot revoke ASA {assetIndex}: its clawback authority is {assetParams.Clawback}, "
                + $"not {signerAddress}. Only the clawback account may move an asset it does not hold — "
                + "refusing to attempt a revocation that is not ours to make.");

        return null;
    }

    /// <summary>
    /// Proves the holder is opted in and holds at least <paramref name="requiredUnits"/>.
    /// Frozen is explicitly ALLOWED: clawback is the operation that still works on a
    /// frozen holding, and every soulbound credential is minted frozen. Returns null when proven.
    /// </summary>
    private async Task<AZOAResult<string>?> RequireClawbackableHoldingAsync(
        string holderAddress, ulong assetIndex, ulong requiredUnits, CancellationToken ct)
    {
        var holding = await ReadAssetHoldingAsync(holderAddress, assetIndex, ct);
        if (holding.IsError)
            return Error<string>(
                $"Cannot prove the holder {holderAddress} holds ASA {assetIndex} "
                + $"({holding.Message}). Refusing to claw back a credential whose holding is unproven.");

        if (holding.Result is null)
            return Error<string>(
                $"The holder {holderAddress} does not hold ASA {assetIndex} (no opt-in). "
                + "The credential is not where the record says it is — refusing to submit a "
                + "revocation that cannot land, and refusing to report one that did not happen.");

        if (holding.Result.Amount < requiredUnits)
            return Error<string>(
                $"The holder {holderAddress} holds {holding.Result.Amount} of ASA {assetIndex}, "
                + $"fewer than the {requiredUnits} unit(s) being revoked. Refusing to submit a "
                + "revocation the chain would reject.");

        return null;
    }

    /// <summary>
    /// Proves the clawback DESTINATION can receive the asset: opted in, read from Algod.
    /// Frozen is explicitly allowed — a clawback lands in a frozen holding, and every
    /// soulbound credential is minted defaultFrozen, so the issuer account this returns
    /// the credential to is frozen by construction. Opt-in is still PROVEN and never
    /// assumed: the chain rejects an asset movement into an account that has not opted in,
    /// and only that account can sign its own opt-in. Returns null when proven.
    /// </summary>
    private async Task<AZOAResult<string>?> RequireClawbackDestinationAsync(
        string destinationAddress, ulong assetIndex, CancellationToken ct)
    {
        var holding = await ReadAssetHoldingAsync(destinationAddress, assetIndex, ct);
        if (holding.IsError)
            return Error<string>(
                $"Cannot prove the revocation destination {destinationAddress} is opted into ASA "
                + $"{assetIndex} ({holding.Message}). Refusing to submit a clawback the chain may reject.");

        if (holding.Result is null)
            return Error<string>(
                $"The revocation destination {destinationAddress} has not opted into ASA {assetIndex}. "
                + "Algorand rejects an asset movement into an account that has not opted in, and the "
                + "account must sign its own opt-in — the platform cannot do it on its behalf. Refusing "
                + "to submit a clawback that cannot land.");

        return null;
    }

    // ─── Build → sign → submit → confirm orchestration (signing-core-keystone) ───

    /// <summary>
    /// Canonical transact pipeline for every value-moving Algorand op: fetch
    /// suggested params, let the caller build the typed transaction, stamp the
    /// common fields, sign via the chain-agnostic signer seam, submit, and poll to
    /// confirmation. Returns the confirmed tx id in <c>Result</c> (the manager
    /// persists it on the BlockchainOperation record via ApplyChainResult).
    /// </summary>
    private async Task<AZOAResult<string>> BuildSignSubmitAsync(
        string signerAddress,
        Func<AlgodSuggestedParams, Address, Transaction> buildTransaction,
        string opLabel,
        SigningContext signingContext,
        CancellationToken ct)
    {
        var submitted = await BuildSignSubmitCoreAsync(signerAddress, buildTransaction, opLabel, signingContext, ct);
        if (submitted.IsError)
            return Error<string>(submitted.Message, submitted.Exception);

        // value-path-wiring M1: a confirm-timeout returns a SUCCESS result whose
        // ConfirmedRound is 0 + PendingConfirmation marker (the tx is broadcast,
        // not failed). Surface the tx id so the manager records Pending + TxHash.
        if (submitted.Result!.PendingConfirmation)
            return Ok(submitted.Result.TxId,
                $"{OperationStatus.PendingConfirmationMarker}: Algorand {opLabel} (tx {submitted.Result.TxId}) " +
                "submitted but not yet confirmed; reconcile against chain truth.");

        return Ok(submitted.Result.TxId, $"Algorand {opLabel} confirmed in round {submitted.Result.ConfirmedRound}");
    }

    /// <summary>ASA-create variant that extracts and returns the real on-chain asset id.</summary>
    private async Task<AZOAResult<string>> CreateAsaWithParamsAsync(
        string creatorAddress, AssetParams assetParams, string opLabel,
        SigningContext signingContext, CancellationToken ct)
    {
        var submitted = await BuildSignSubmitCoreAsync(
            creatorAddress,
            (paramsInfo, sender) => new AssetCreateTransaction
            {
                Sender = sender,
                AssetParams = assetParams,
            },
            opLabel,
            signingContext,
            ct);

        if (submitted.IsError)
            return Error<string>(submitted.Message, submitted.Exception);

        // value-path-wiring M1: a confirm-timeout on an ASA-create has no asset
        // index yet (the tx is broadcast, not confirmed). Return the tx id with the
        // pending marker so the manager records Pending + TxHash for reconciliation,
        // rather than a false error.
        if (submitted.Result!.PendingConfirmation)
            return Ok(submitted.Result.TxId,
                $"{OperationStatus.PendingConfirmationMarker}: Algorand {opLabel} (tx {submitted.Result.TxId}) " +
                "submitted but not yet confirmed; the asset id resolves once it confirms.");

        if (submitted.Result.AssetIndex is not > 0)
            return Error<string>(
                $"ASA created (tx {submitted.Result.TxId}) but the confirmation did not report an asset index");

        return Ok(
            submitted.Result.AssetIndex.Value.ToString(),
            $"Algorand {opLabel} confirmed: asset id {submitted.Result.AssetIndex} (tx {submitted.Result.TxId}, round {submitted.Result.ConfirmedRound})");
    }

    private async Task<AZOAResult<ConfirmedTxn>> BuildSignSubmitCoreAsync(
        string signerAddress,
        Func<AlgodSuggestedParams, Address, Transaction> buildTransaction,
        string opLabel,
        SigningContext signingContext,
        CancellationToken ct)
    {
        if (_signerFactory is null)
            return ErrorT<ConfirmedTxn>(
                $"Cannot {opLabel}: no transaction signer is configured for Algorand.");

        // 1. Suggested params (idempotent read — safe to retry).
        AlgodSuggestedParams paramsInfo;
        try
        {
            paramsInfo = await ExecuteWithRetryAsync(
                async () => await AlgodHttpClient.GetFromJsonAsync<AlgodSuggestedParams>(
                    "/v2/transactions/params", cancellationToken: ct)
                    ?? throw new InvalidOperationException("Algod returned no suggested params"),
                ct: ct,
                safety: RetrySafety.Idempotent);
        }
        catch (Exception ex)
        {
            return ErrorT<ConfirmedTxn>($"Failed to fetch suggested params to {opLabel}.", ex);
        }

        // 2. Build + stamp common fields.
        Transaction txn;
        try
        {
            var sender = new Address(signerAddress);
            txn = buildTransaction(paramsInfo, sender);
            ApplySuggestedParams(txn, paramsInfo);
        }
        catch (Exception ex)
        {
            return ErrorT<ConfirmedTxn>($"Failed to build transaction to {opLabel}.", ex);
        }

        // 3. Sign via the custody choke point (value-path-wiring C1). The key bytes
        //    are resolved and zeroed inside the custody resolver; only the signed
        //    envelope leaves. The signer resolution depends on the SigningContext:
        //    user-wallet op → WithSigningKeyAsync (IDOR-guarded); platform/ASA-admin
        //    op → WithPlatformSigningKeyAsync. A user context that cannot be resolved
        //    returns a CLEAR ERROR — it NEVER falls back to the platform key.
        AZOAResult<byte[]> signResult;
        try
        {
            var canonicalUnsigned = Encoder.EncodeToMsgPackOrdered(txn);
            signResult = await SignViaCustodyAsync(canonicalUnsigned, opLabel, signingContext);
        }
        catch (Exception ex)
        {
            return ErrorT<ConfirmedTxn>($"Failed to sign transaction to {opLabel}.", ex);
        }

        if (signResult.IsError || signResult.Result is null)
            return ErrorT<ConfirmedTxn>($"Signing failed to {opLabel}: {signResult.Message}", signResult.Exception);

        var txId = txn.TxID();

        // 4. Submit (BROADCAST — never auto-retry post-send: double-spend guard).
        //    Only an Algod 4xx answer proves the pool refused this txid; any other failure is
        //    outcome-unknown and is settled from chain truth below (see Providers/Blockchain/AGENTS.md §broadcast-outcome).
        HttpStatusCode? refusedWith = null;
        try
        {
            await ExecuteWithRetryAsync(
                async () =>
                {
                    using var content = new ByteArrayContent(signResult.Result);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/x-binary");
                    var resp = await AlgodHttpClient.PostAsync("/v2/transactions", content, ct);
                    if (IsDefinitiveBroadcastRefusal(resp.StatusCode))
                        refusedWith = resp.StatusCode;
                    resp.EnsureSuccessStatusCode();
                },
                ct: ct,
                safety: RetrySafety.Broadcast);
        }
        catch (Exception ex) when (refusedWith is not null)
        {
            return ErrorT<ConfirmedTxn>(
                $"Algod refused the transaction to {opLabel} (tx {txId}, HTTP {(int)refusedWith.Value}); nothing entered the pool.", ex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Broadcast outcome unknown for Algorand {OpLabel} (tx {TxId}); settling from chain truth.", opLabel, txId);
            if (ct.IsCancellationRequested)
                return OutcomeUnknown(txId, opLabel);
        }

        // 5. Poll to confirmation (idempotent reads).
        return await WaitForConfirmationAsync(txId, opLabel, ct);
    }

    /// <summary>Stamp fee + validity window + genesis identity from the suggested params onto the txn.</summary>
    private static void ApplySuggestedParams(Transaction txn, AlgodSuggestedParams p)
    {
        var firstValid = (ulong)Math.Max(0, p.LastRound);
        txn.FirstValid = firstValid;
        txn.LastValid = firstValid + 1000;
        txn.GenesisId = p.GenesisId;
        if (!string.IsNullOrWhiteSpace(p.GenesisHashB64))
            txn.GenesisHash = new Digest(p.GenesisHashB64);

        // Use the suggested flat min fee (params.fee is per-byte and 0 on most
        // networks; min-fee is the floor that actually gets the tx accepted).
        var fee = (ulong)Math.Max(p.Fee, p.MinFee);
        txn.SetFee(fee == 0 ? 1000UL : fee);
    }

    /// <summary>An Algod 4xx (other than 408) is a pool refusal of this exact txid: nothing was accepted.</summary>
    internal static bool IsDefinitiveBroadcastRefusal(HttpStatusCode status)
        => (int)status is >= 400 and < 500 && status != HttpStatusCode.RequestTimeout;

    /// <summary>A broadcast whose acceptance is unknown: reported as pending with its txid, never as a failure.</summary>
    private static AZOAResult<ConfirmedTxn> OutcomeUnknown(string txId, string opLabel)
        => new()
        {
            IsError = false,
            Result = new ConfirmedTxn(txId, ConfirmedRound: 0, AssetIndex: null, PendingConfirmation: true),
            Message = $"Broadcast of {txId} to {opLabel} was not acknowledged; recorded pending — reconcile via GetTransactionStatusAsync.",
        };

    private async Task<AZOAResult<ConfirmedTxn>> WaitForConfirmationAsync(
        string txId, string opLabel, CancellationToken ct)
    {
        const int maxPolls = 10;
        for (var attempt = 0; attempt < maxPolls; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var pending = await AlgodHttpClient.GetFromJsonAsync<AlgodPendingTransactionInfo>(
                    $"/v2/transactions/pending/{txId}", cancellationToken: ct);

                if (pending is not null)
                {
                    if (!string.IsNullOrWhiteSpace(pending.PoolError))
                        return ErrorT<ConfirmedTxn>($"Transaction rejected by the pool while trying to {opLabel}: {pending.PoolError}");

                    if (pending.ConfirmedRound > 0)
                        return new AZOAResult<ConfirmedTxn>
                        {
                            IsError = false,
                            Result = new ConfirmedTxn(txId, pending.ConfirmedRound, pending.AssetIndex, PendingConfirmation: false),
                            Message = $"confirmed in round {pending.ConfirmedRound}"
                        };
                }
            }
            catch (HttpRequestException)
            {
                // 404 while the node has not yet seen it in its pending pool — retry.
            }

            await Task.Delay(1000, ct);
        }

        // value-path-wiring M1: the tx WAS broadcast; it simply has not confirmed
        // within the poll window. Returning an error here would record the op
        // Failed WITHOUT a TxHash → a slow-but-valid tx becomes permanently
        // false-Failed and a retry could double-submit. Instead return a SUCCESS
        // result carrying the txId with PendingConfirmation=true so the manager
        // records the op Pending + Parameters["TxHash"]=txId and reconciliation
        // settles it from chain truth.
        return new AZOAResult<ConfirmedTxn>
        {
            IsError = false,
            Result = new ConfirmedTxn(txId, ConfirmedRound: 0, AssetIndex: null, PendingConfirmation: true),
            Message =
                $"Transaction {txId} submitted but not confirmed within {maxPolls} rounds while trying to {opLabel}; " +
                "recorded pending — reconcile via GetTransactionStatusAsync."
        };
    }

    private async Task<AZOAResult<byte[][]>> SignAtomicTransferGroupViaCustodyAsync(
        Transaction[] transactions,
        SigningContext signingContext,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await SignViaCustodyAsync(
            "submit atomic transfer group",
            signingContext,
            keyBytes =>
            {
                using var material = new SigningKeyMaterial(keyBytes);
                var signingAddress = new AlgoAccount(keyBytes).Address.EncodeAsString();
                if (!string.Equals(
                        transactions[0].Sender.EncodeAsString(),
                        signingAddress,
                        StringComparison.Ordinal))
                {
                    return Task.FromResult(new AZOAResult<byte[][]>
                    {
                        IsError = true,
                        Message =
                            "Atomic transfer groups require the shared sender to match the resolved signing key; " +
                            "rekeyed and multisig senders are not supported.",
                    });
                }

                var signer = _signerFactory!.GetSigner(ChainType);
                var signed = new byte[transactions.Length][];
                for (var index = 0; index < transactions.Length; index++)
                {
                    var leg = signer.Sign(Encoder.EncodeToMsgPackOrdered(transactions[index]), material);
                    if (leg.IsError || leg.Result is null)
                    {
                        return Task.FromResult(new AZOAResult<byte[][]>
                        {
                            IsError = true,
                            Message = leg.Message,
                            Exception = leg.Exception,
                        });
                    }

                    signed[index] = leg.Result;
                }

                return Task.FromResult(new AZOAResult<byte[][]> { Result = signed });
            });
    }

    private async Task<AZOAResult<AtomicTransferGroupSubmissionState>> WaitForAtomicTransferGroupConfirmationAsync(
        string primaryTransactionId,
        string treasuryTransactionId,
        CancellationToken ct)
    {
        const int maxPolls = 10;
        var primaryConfirmed = false;
        var treasuryConfirmed = false;
        for (var attempt = 0; attempt < maxPolls; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var primary = await ReadAtomicTransferLegAsync(primaryTransactionId, ct);
            if (primary.IsError)
                return Error<AtomicTransferGroupSubmissionState>(primary.Message, primary.Exception);
            primaryConfirmed |= primary.Result!.Confirmed;

            var treasury = await ReadAtomicTransferLegAsync(treasuryTransactionId, ct);
            if (treasury.IsError)
                return Error<AtomicTransferGroupSubmissionState>(treasury.Message, treasury.Exception);
            treasuryConfirmed |= treasury.Result!.Confirmed;

            if (primaryConfirmed && treasuryConfirmed)
            {
                return new AZOAResult<AtomicTransferGroupSubmissionState>
                {
                    Result = AtomicTransferGroupSubmissionState.Confirmed,
                    Message = "Algorand atomic transfer group confirmed.",
                };
            }

            if (primaryConfirmed || treasuryConfirmed)
            {
                return new AZOAResult<AtomicTransferGroupSubmissionState>
                {
                    Result = AtomicTransferGroupSubmissionState.PendingConfirmation,
                    Message = "Algorand atomic transfer group has an incomplete confirmation observation; reconcile both legs before any terminal transition.",
                };
            }

            await Task.Delay(1000, ct);
        }

        return new AZOAResult<AtomicTransferGroupSubmissionState>
        {
            Result = AtomicTransferGroupSubmissionState.PendingConfirmation,
            Message = primaryConfirmed || treasuryConfirmed
                ? "Algorand atomic transfer group has an incomplete confirmation observation; reconcile both legs before any terminal transition."
                : "Algorand atomic transfer group was submitted but is pending confirmation; reconcile both legs before any terminal transition.",
        };
    }

    private async Task<AZOAResult<PendingAtomicTransferLegObservation>> ReadAtomicTransferLegAsync(
        string transactionId,
        CancellationToken ct)
    {
        try
        {
            var pending = await AlgodHttpClient.GetFromJsonAsync<AlgodPendingTransactionInfo>(
                $"/v2/transactions/pending/{transactionId}", cancellationToken: ct);
            if (!string.IsNullOrWhiteSpace(pending?.PoolError))
            {
                return Error<PendingAtomicTransferLegObservation>(
                    $"Atomic transfer group leg {transactionId} was rejected by the pool: {pending.PoolError}");
            }

            return new AZOAResult<PendingAtomicTransferLegObservation>
            {
                Result = new PendingAtomicTransferLegObservation(pending?.ConfirmedRound > 0),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return new AZOAResult<PendingAtomicTransferLegObservation>
            {
                Result = new PendingAtomicTransferLegObservation(Confirmed: false),
            };
        }
        catch (HttpRequestException ex)
        {
            return Error<PendingAtomicTransferLegObservation>(
                $"Failed to read atomic transfer group leg {transactionId}.", ex);
        }
    }

    private async Task<AtomicTransferLegObservation> ObserveAtomicTransferLegAsync(
        string transactionId,
        string expectedGroupId,
        AtomicTransferObservationEffect expectedEffect,
        ulong expectedAssetId,
        CancellationToken ct)
    {
        var indexer = IndexerHttpClient;
        if (indexer is null)
        {
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algorand Indexer is required for confirmed atomic-group evidence.");
        }

        try
        {
            using var response = await indexer.GetAsync($"/v2/transactions/{Uri.EscapeDataString(transactionId)}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return await ObservePendingAtomicTransferLegAsync(transactionId, ct);
            if (!response.IsSuccessStatusCode)
            {
                return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                    $"Algorand Indexer returned {(int)response.StatusCode}.");
            }

            var indexed = await response.Content.ReadFromJsonAsync<IndexerTransactionResponse>(cancellationToken: ct);
            return ValidateIndexedAtomicTransferLeg(transactionId, expectedGroupId, expectedEffect, expectedAssetId,
                indexed?.Transaction);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algorand Indexer observation timed out.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Algorand Indexer lookup failed for atomic leg {TxId}.", transactionId);
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algorand Indexer request failed.");
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Algorand Indexer returned unreadable JSON for atomic leg {TxId}.", transactionId);
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algorand Indexer returned an unreadable response.");
        }
        catch (NotSupportedException ex)
        {
            _logger.LogWarning(ex, "Algorand Indexer returned unsupported content for atomic leg {TxId}.", transactionId);
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algorand Indexer returned an unreadable response.");
        }
    }

    private async Task<AtomicTransferLegObservation> ObservePendingAtomicTransferLegAsync(
        string transactionId,
        CancellationToken ct)
    {
        try
        {
            using var response = await AlgodHttpClient.GetAsync(
                $"/v2/transactions/pending/{Uri.EscapeDataString(transactionId)}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return Observation(transactionId, AtomicTransferLegObservationVerdict.Unseen);
            if (!response.IsSuccessStatusCode)
            {
                return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                    $"Algod returned {(int)response.StatusCode}.");
            }

            var pending = await response.Content.ReadFromJsonAsync<AlgodPendingTransactionInfo>(cancellationToken: ct);
            if (pending is null)
            {
                return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                    "Algod returned no pending transaction evidence.");
            }
            if (!string.IsNullOrWhiteSpace(pending.PoolError))
                return Observation(transactionId, AtomicTransferLegObservationVerdict.PoolRejected, pending.PoolError);

            return Observation(transactionId, AtomicTransferLegObservationVerdict.Pending);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algod pending observation timed out.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Algod pending lookup failed for atomic leg {TxId}.", transactionId);
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algod pending request failed.");
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Algod returned unreadable JSON for pending atomic leg {TxId}.", transactionId);
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algod returned an unreadable pending transaction response.");
        }
        catch (NotSupportedException ex)
        {
            _logger.LogWarning(ex, "Algod returned unsupported content for pending atomic leg {TxId}.", transactionId);
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algod returned an unreadable pending transaction response.");
        }
    }

    private static AtomicTransferLegObservation ValidateIndexedAtomicTransferLeg(
        string transactionId,
        string expectedGroupId,
        AtomicTransferObservationEffect expectedEffect,
        ulong expectedAssetId,
        IndexerTransactionInfo? transaction)
    {
        if (transaction is null)
        {
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Unavailable,
                "Algorand Indexer returned no transaction evidence.");
        }
        if (transaction.ConfirmedRound <= 0)
            return Observation(transactionId, AtomicTransferLegObservationVerdict.Pending);

        var assetTransfer = transaction.AssetTransfer;
        var matches = string.Equals(transaction.Id, transactionId, StringComparison.Ordinal)
            && string.Equals(transaction.Group, expectedGroupId, StringComparison.Ordinal)
            && string.Equals(transaction.Sender, expectedEffect.FromAddress, StringComparison.Ordinal)
            && string.Equals(transaction.TxType, "axfer", StringComparison.Ordinal)
            && assetTransfer is not null
            && assetTransfer.AssetId == expectedAssetId
            && string.Equals(assetTransfer.Receiver, expectedEffect.ToAddress, StringComparison.Ordinal)
            && assetTransfer.Amount == expectedEffect.Amount
            && string.IsNullOrEmpty(assetTransfer.CloseTo)
            && string.IsNullOrEmpty(assetTransfer.RevocationTarget)
            && string.IsNullOrEmpty(transaction.RekeyTo);
        return matches
            ? Observation(transactionId, AtomicTransferLegObservationVerdict.Confirmed, confirmedRound: transaction.ConfirmedRound)
            : Observation(transactionId, AtomicTransferLegObservationVerdict.Mismatched,
                "Confirmed Indexer evidence does not match the immutable atomic-group leg.", transaction.ConfirmedRound);
    }

    private static AtomicTransferGroupObservationVerdict AggregateObservation(
        AtomicTransferLegObservation primary,
        AtomicTransferLegObservation treasury)
    {
        if (primary.Verdict == AtomicTransferLegObservationVerdict.Mismatched
            || treasury.Verdict == AtomicTransferLegObservationVerdict.Mismatched
            || (primary.Verdict == AtomicTransferLegObservationVerdict.Confirmed
                && treasury.Verdict == AtomicTransferLegObservationVerdict.Confirmed
                && primary.ConfirmedRound != treasury.ConfirmedRound))
        {
            return AtomicTransferGroupObservationVerdict.Mismatched;
        }
        if (primary.Verdict == AtomicTransferLegObservationVerdict.PoolRejected
            || treasury.Verdict == AtomicTransferLegObservationVerdict.PoolRejected)
        {
            return AtomicTransferGroupObservationVerdict.Rejected;
        }
        if (primary.Verdict == AtomicTransferLegObservationVerdict.Unavailable
            || treasury.Verdict == AtomicTransferLegObservationVerdict.Unavailable)
        {
            return AtomicTransferGroupObservationVerdict.Unavailable;
        }
        return primary.Verdict == AtomicTransferLegObservationVerdict.Confirmed
            && treasury.Verdict == AtomicTransferLegObservationVerdict.Confirmed
            ? AtomicTransferGroupObservationVerdict.Confirmed
            : AtomicTransferGroupObservationVerdict.Incomplete;
    }

    private static AtomicTransferLegObservation Observation(
        string transactionId,
        AtomicTransferLegObservationVerdict verdict,
        string? detail = null,
        long? confirmedRound = null) =>
        new(transactionId, verdict, confirmedRound, detail);

    private static bool IsCanonicalAlgorandTransactionId(string? value)
    {
        if (value is null || value.Length != 52 || value[^1] is not ('A' or 'Q'))
            return false;

        foreach (var character in value)
        {
            if ((character < 'A' || character > 'Z') && (character < '2' || character > '7'))
                return false;
        }

        return true;
    }

    private static bool IsCanonicalAlgorandGroupId(string? value)
    {
        if (value is null || value.Length != 44)
            return false;

        try
        {
            var bytes = Convert.FromBase64String(value);
            return bytes.Length == 32
                && string.Equals(Convert.ToBase64String(bytes), value, StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] JoinSignedGroup(IReadOnlyList<byte[]> signedLegs)
    {
        if (signedLegs.Count != 2 || signedLegs.Any(static leg => leg is null || leg.Length == 0))
            throw new InvalidOperationException("An atomic Algorand transfer group requires two signed legs.");

        var length = checked(signedLegs[0].Length + signedLegs[1].Length);
        var payload = new byte[length];
        Buffer.BlockCopy(signedLegs[0], 0, payload, 0, signedLegs[0].Length);
        Buffer.BlockCopy(signedLegs[1], 0, payload, signedLegs[0].Length, signedLegs[1].Length);
        return payload;
    }

    private AssetParams BuildAssetParams(
        string name, string unitName, ulong total, ulong decimals, bool defaultFrozen,
        string managerAddress, string reserveAddress, string freezeAddress, string clawbackAddress,
        string? url, byte[]? metadataHash)
    {
        return new AssetParams
        {
            Name = name,
            UnitName = unitName,
            Total = total,
            Decimals = decimals,
            DefaultFrozen = defaultFrozen,
            Manager = ToAddressOrNull(managerAddress),
            Reserve = ToAddressOrNull(reserveAddress),
            Freeze = ToAddressOrNull(freezeAddress),
            Clawback = ToAddressOrNull(clawbackAddress),
            Url = url,
            MetadataHash = metadataHash,
        };
    }

    private static Address? ToAddressOrNull(string? address)
        => string.IsNullOrWhiteSpace(address) || !Address.IsValid(address) ? null : new Address(address);

    /// <summary>
    /// value-path-wiring C1: resolve the signing key through the audited custody
    /// choke point (<see cref="IKeyCustodyService"/>) and return the signed
    /// envelope. The key bytes are resolved + zeroed INSIDE the custody resolver;
    /// only the signed envelope leaves this method.
    /// <list type="bullet">
    /// <item><b>Per-user op</b> (<c>!IsPlatform</c>): routes through
    /// <see cref="IKeyCustodyService.WithSigningKeyAsync{T}"/>, inheriting its IDOR
    /// guard (the user must own the wallet) and platform-wallet-type guard.</item>
    /// <item><b>Platform / ASA-admin op</b> (<c>IsPlatform</c>): routes through
    /// <see cref="IKeyCustodyService.WithPlatformSigningKeyAsync{T}"/>.</item>
    /// </list>
    /// INTERIM SAFETY: a per-user context that does not resolve to a real wallet is
    /// a CLEAR ERROR — it NEVER falls back to the platform key (the silent mis-sign
    /// the review flagged). The unconditional config-mnemonic load for user ops is
    /// gone; the platform mnemonic is now reachable ONLY via the platform door.
    /// </summary>
    private async Task<AZOAResult<byte[]>> SignViaCustodyAsync(
        byte[] canonicalUnsigned, string opLabel, SigningContext ctx)
    {
        // The signing delegate: hand the decrypted key bytes to the chain-agnostic
        // signer. Runs inside the custody resolver's decrypt→sign→zero scope.
        Func<byte[], Task<AZOAResult<byte[]>>> sign = keyBytes =>
        {
            using var material = new SigningKeyMaterial(keyBytes);
            return Task.FromResult(_signerFactory!.GetSigner(ChainType).Sign(canonicalUnsigned, material));
        };

        // Resolve the (scoped) custody service. The provider is a singleton, so a
        // production custody instance is resolved per-op from a fresh scope (the
        // AlgorandFaucet precedent); a directly-injected _custodyService is the
        // unit-test seam.
        if (_custodyService is not null)
            return await SignWithCustodyAsync(_custodyService, opLabel, ctx, sign);

        if (_custodyScopeFactory is not null)
        {
            using var scope = _custodyScopeFactory.CreateScope();
            var custody = scope.ServiceProvider.GetRequiredService<IKeyCustodyService>();
            return await SignWithCustodyAsync(custody, opLabel, ctx, sign);
        }

        // No custody wired (signing-core tests / interim testnet). The platform key
        // is still reachable via the platform door ONLY; a per-user op fails closed
        // (it must never fall back to the platform key — value-path-wiring C1).
        if (!ctx.IsPlatform)
            return UserContextNotResolvable<byte[]>(opLabel);

        return await SignWithFallbackPlatformKeyAsync(opLabel, sign);
    }

    private async Task<AZOAResult<T>> SignViaCustodyAsync<T>(
        string opLabel,
        SigningContext ctx,
        Func<byte[], Task<AZOAResult<T>>> sign)
    {
        if (_custodyService is not null)
            return await SignWithCustodyAsync(_custodyService, opLabel, ctx, sign);

        if (_custodyScopeFactory is not null)
        {
            using var scope = _custodyScopeFactory.CreateScope();
            var custody = scope.ServiceProvider.GetRequiredService<IKeyCustodyService>();
            return await SignWithCustodyAsync(custody, opLabel, ctx, sign);
        }

        if (!ctx.IsPlatform)
            return UserContextNotResolvable<T>(opLabel);

        return await SignWithFallbackPlatformKeyAsync(opLabel, sign);
    }

    /// <summary>
    /// Route signing through the custody choke point. Per-user ops use the
    /// IDOR-guarded <see cref="IKeyCustodyService.WithSigningKeyAsync{T}"/>;
    /// platform/ASA-admin ops use
    /// <see cref="IKeyCustodyService.WithPlatformSigningKeyAsync{T}"/>. A per-user
    /// context with no resolvable wallet/user fails closed — never the platform key.
    /// </summary>
    private static async Task<AZOAResult<T>> SignWithCustodyAsync<T>(
        IKeyCustodyService custody, string opLabel, SigningContext ctx,
        Func<byte[], Task<AZOAResult<T>>> sign)
    {
        // tenant-consent-delegation C1/C2/AC4/AC4b: route BOTH the platform and the
        // per-user resolve through the consent-aware overloads, passing the full
        // SigningContext so the custody seam runs the LIVE grant check before any
        // decrypt. A tenant-driven op (ctx.IsTenantDriven) with no covering grant
        // fails closed — on the platform key (Grant/FungibleTokenCreate) AND the
        // user key (Transfer/Refund) alike. Non-tenant-driven ⇒ no grant required.
        if (ctx.IsPlatform)
            return Flatten(await custody.WithPlatformSigningKeyAsync(true, ctx, sign), opLabel);

        if (!ctx.IsResolvableUserContext)
            return UserContextNotResolvable<T>(opLabel);

        return Flatten(await custody.WithSigningKeyAsync(ctx, sign), opLabel);
    }

    /// <summary>
    /// Platform-only fallback resolver (signing-core / interim testnet) used ONLY
    /// when no <see cref="IKeyCustodyService"/> is wired. Loads the config platform
    /// mnemonic via the platform door equivalent and signs. A per-user op never
    /// reaches here (it fails closed above), so the unconditional config-mnemonic
    /// load the review flagged for user ops is gone.
    /// </summary>
    private async Task<AZOAResult<T>> SignWithFallbackPlatformKeyAsync<T>(
        string opLabel, Func<byte[], Task<AZOAResult<T>>> sign)
    {
        // Fail-closed backstop (security review): the ungated platform-key fallback (no
        // custody service ⇒ no consent gate) must NEVER run in a real deployment. A
        // deployed app always sets ASPNETCORE_ENVIRONMENT explicitly (Production /
        // Staging), so we DENY there — a missing custody service in those environments
        // is a DI regression and silently signing ungated would defeat the whole consent
        // chokepoint. Everywhere else (Development, IntegrationTest, or an UNSET env as
        // in unit tests) the fallback is permitted: those contexts have no real value at
        // stake and exercise the signing path directly. Deny-list, not allow-list, so an
        // unrecognised future test env still works while production stays closed.
        var aspnetEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? string.Empty;
        var isProtectedEnv = aspnetEnv.Equals("Production", StringComparison.OrdinalIgnoreCase)
            || aspnetEnv.Equals("Staging", StringComparison.OrdinalIgnoreCase);
        if (isProtectedEnv)
            return new AZOAResult<T>
            {
                IsError = true,
                Message =
                    $"Cannot {opLabel}: platform signing fallback is disabled in {aspnetEnv}; " +
                    "the custody service must be wired."
            };

        if (_keyService is null)
            return new AZOAResult<T>
            {
                IsError = true,
                Message =
                    $"Cannot {opLabel}: no custody service and no platform key supply are wired."
            };

        var mnemonic = _config.GetValue<string>(KeyCustodyService.PlatformMnemonicConfigPath);
        if (string.IsNullOrWhiteSpace(mnemonic))
            return new AZOAResult<T>
            {
                IsError = true,
                Message = $"Cannot {opLabel}: no platform signing key configured."
            };

        // Same representation WalletKeyService persists (Algorand2 ClearTextPrivateKey).
        // Copied into a buffer this method owns so it can be zeroed after signing.
        byte[] key = (byte[])new AlgoAccount(mnemonic.Trim()).KeyPair.ClearTextPrivateKey.Clone();
        try
        {
            return await sign(key);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Derive the platform (custodial) account address from the same platform
    /// mnemonic the signer uses (<c>AZOA:Algorand:PlatformMnemonic</c>), so the
    /// transaction Sender matches the key that signs it. Returns null when no
    /// platform mnemonic is configured — the caller then fails CLOSED with a clear
    /// config error instead of fabricating a bridge lock. Used by the bridge lock,
    /// whose interface signature carries no explicit signer address.
    /// </summary>
    private string? ResolvePlatformAddress()
    {
        var mnemonic = _config.GetValue<string>(KeyCustodyService.PlatformMnemonicConfigPath);
        if (string.IsNullOrWhiteSpace(mnemonic))
            return null;
        try
        {
            return new AlgoAccount(mnemonic.Trim()).Address.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static AZOAResult<T> UserContextNotResolvable<T>(string opLabel) =>
        new()
        {
            IsError = true,
            Message =
                $"Cannot {opLabel}: a per-user custodial signature was requested but the signing " +
                "context has no resolvable wallet/user (or no custody service is wired). Refusing " +
                "to fall back to the platform key (value-path-wiring C1 interim safety)."
        };

    /// <summary>
    /// Flatten the custody resolver's outer <see cref="AZOAResult{T}"/> (which
    /// carries resolve-time errors: wallet not found, IDOR rejection, no platform
    /// key) and the signer's inner result (sign-time errors) into one result.
    /// </summary>
    private static AZOAResult<T> Flatten<T>(AZOAResult<AZOAResult<T>> outer, string opLabel)
    {
        if (outer.IsError || outer.Result is null)
            return new AZOAResult<T>
            {
                IsError = true,
                Message = string.IsNullOrWhiteSpace(outer.Message)
                    ? $"Signer resolution failed to {opLabel}."
                    : outer.Message,
                Exception = outer.Exception
            };
        return outer.Result;
    }

    private AZOAResult<T> ErrorT<T>(string message, Exception? ex = null)
    {
        _logger.LogError(ex, "{ChainType} error: {Message}", ChainType, message);
        return new AZOAResult<T> { IsError = true, Message = message, Exception = ex };
    }

    private sealed record ConfirmedTxn(string TxId, long ConfirmedRound, ulong? AssetIndex, bool PendingConfirmation);
    private sealed record PendingAtomicTransferLegObservation(bool Confirmed);

    // ─── REST API DTOs ───

    private class AlgodAccountInfo
    {
        [System.Text.Json.Serialization.JsonPropertyName("amount")]
        public long Amount { get; set; }
        /// <summary>Algod's own account minimum; authoritative because it counts apps and boxes too.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("min-balance")]
        public long MinBalance { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("assets")]
        public List<AlgodAssetHolding>? Assets { get; set; }
        /// <summary>Present only when the account has been rekeyed: the key now authorised to sign for it.</summary>
        [System.Text.Json.Serialization.JsonPropertyName("auth-addr")]
        public string? AuthAddress { get; set; }
    }

    private class AlgodAssetHolding
    {
        [System.Text.Json.Serialization.JsonPropertyName("asset-id")]
        public long AssetId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("amount")]
        public ulong Amount { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("is-frozen")]
        public bool IsFrozen { get; set; }
    }

    // Algod GET /v2/assets/{asset-id}: the settlement authority for creator + total supply.
    private class AlgodAssetResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("index")]
        public ulong Index { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("params")]
        public AlgodAssetOnChainParams? Params { get; set; }
    }

    private class AlgodAssetOnChainParams
    {
        [System.Text.Json.Serialization.JsonPropertyName("creator")]
        public string? Creator { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("total")]
        public ulong Total { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("manager")]
        public string? Manager { get; set; }
        /// <summary>The clawback authority — the only account that may move this asset out of another's holding (D19).</summary>
        [System.Text.Json.Serialization.JsonPropertyName("clawback")]
        public string? Clawback { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("decimals")]
        public int Decimals { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("default-frozen")]
        public bool DefaultFrozen { get; set; }
    }

    private class AlgodStatus
    {
        [System.Text.Json.Serialization.JsonPropertyName("last-round")]
        public long LastRound { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("last-version")]
        public string? LastVersion { get; set; }
    }

    // Algod GET /v2/transactions/params: suggested params for building a tx.
    private class AlgodSuggestedParams
    {
        [System.Text.Json.Serialization.JsonPropertyName("fee")]
        public long Fee { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("min-fee")]
        public long MinFee { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("last-round")]
        public long LastRound { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("genesis-id")]
        public string? GenesisId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("genesis-hash")]
        public string? GenesisHashB64 { get; set; }
    }

    // Algod GET /v2/transactions/pending/{txid}: confirmed-round is 0 while the
    // tx is still in the pool; the inner "txn" carries the signed transaction;
    // "asset-index" is populated on a confirmed ASA-create; "pool-error" is a
    // non-empty rejection reason.
    private class AlgodPendingTransactionInfo
    {
        [System.Text.Json.Serialization.JsonPropertyName("confirmed-round")]
        public long ConfirmedRound { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("asset-index")]
        public ulong? AssetIndex { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("pool-error")]
        public string? PoolError { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("txn")]
        public AlgodSignedTxn? Txn { get; set; }
    }

    private class AlgodSignedTxn
    {
        [System.Text.Json.Serialization.JsonPropertyName("txn")]
        public AlgodTxnFields? Transaction { get; set; }
    }

    private class AlgodTxnFields
    {
        [System.Text.Json.Serialization.JsonPropertyName("fee")]
        public long Fee { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("snd")]
        public string? Sender { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("type")]
        public string? TxType { get; set; }
    }

    // Indexer GET /v2/transactions/{txid}: wraps the confirmed record under
    // "transaction" with flat confirmed-round / fee / sender / tx-type fields.
    private class IndexerTransactionResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("transaction")]
        public IndexerTransactionInfo? Transaction { get; set; }
    }

    private class IndexerTransactionInfo
    {
        [System.Text.Json.Serialization.JsonPropertyName("id")]
        public string? Id { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("confirmed-round")]
        public long ConfirmedRound { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("group")]
        public string? Group { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("fee")]
        public long Fee { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("sender")]
        public string? Sender { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("tx-type")]
        public string? TxType { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("rekey-to")]
        public string? RekeyTo { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("asset-transfer-transaction")]
        public IndexerAssetTransfer? AssetTransfer { get; set; }
    }

    private class IndexerAssetTransfer
    {
        [System.Text.Json.Serialization.JsonPropertyName("asset-id")]
        public ulong AssetId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("amount")]
        public ulong Amount { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("receiver")]
        public string? Receiver { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("close-to")]
        public string? CloseTo { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("revocation-target")]
        public string? RevocationTarget { get; set; }
    }

    private class IndexerAssetResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("asset")]
        public IndexerAssetDetail? Asset { get; set; }
    }

    private class IndexerAssetDetail
    {
        [System.Text.Json.Serialization.JsonPropertyName("params")]
        public IndexerAssetParams? Params { get; set; }
    }

    private class IndexerAssetParams
    {
        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string? Name { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("unit-name")]
        public string? UnitName { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("total")]
        public long Total { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("decimals")]
        public int Decimals { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("creator")]
        public string? Creator { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("url")]
        public string? Url { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("default-frozen")]
        public bool DefaultFrozen { get; set; }
    }

    private class IndexerAssetsListResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("assets")]
        public List<IndexerAssetListItem>? Assets { get; set; }
    }

    private class IndexerAssetListItem
    {
        [System.Text.Json.Serialization.JsonPropertyName("asset-id")]
        public long AssetId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("amount")]
        public long Amount { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("is-frozen")]
        public bool IsFrozen { get; set; }
    }
}
