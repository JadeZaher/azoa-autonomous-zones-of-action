using System.Net;
using System.Text.Json;
using Algorand.Algod.Model.Transactions;
using Algorand.Utils;
using AZOA.WebAPI.Core;
using AZOA.WebAPI.Core.Signing;
using AZOA.WebAPI.Helpers;
using AZOA.WebAPI.Interfaces;
using AZOA.WebAPI.Interfaces.Managers;
using AZOA.WebAPI.Interfaces.Stores;
using AZOA.WebAPI.Models.Blockchain;
using AZOA.WebAPI.Models.Requests;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Models.Signing;
using AZOA.WebAPI.Persistence.SurrealDb.Models;
using AZOA.WebAPI.Providers.Blockchain;
using AZOA.WebAPI.Providers.Blockchain.Algorand;
using AZOA.WebAPI.Providers.Stores.Surreal;
using AZOA.WebAPI.Services.Admin;
using AZOA.WebAPI.Services.Custody;
using AZOA.WebAPI.Services.Fungible;
using AZOA.WebAPI.Services.Governance;
using AZOA.WebAPI.Services.Reserve;
using AZOA.WebAPI.Services.Signing;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SurrealForge.Client;
using SurrealForge.Client.Connection;
using SurrealForge.Client.Query;
using AlgoAccount = Algorand.Algod.Model.Account;
using UserRow = AZOA.WebAPI.Persistence.SurrealDb.Models.User;

namespace AZOA.WebAPI.IntegrationTests.Persistence.Surreal;

/// <summary>Single genesis confirm end to end: real Surreal, real Algorand provider and signing; only algod/indexer HTTP and key custody are faked.</summary>
public sealed class PlatformGenesisConfirmTests : IAsyncLifetime
{
    private const string Total = "1000000000000000";
    private readonly string _namespace = $"test{Guid.NewGuid():N}";
    private readonly Guid _operator = NodeOperatorIdentity.UserId;
    private readonly AlgoAccount _reserve = new();
    private readonly FakeChain _chain = new();
    private ISurrealConnection _connection = null!;
    private ISurrealExecutor _executor = null!;
    private ServiceProvider _custodyScope = null!;
    private SurrealFungibleCreationStore _store = null!;
    private SurrealPlatformTokenStore _tokens = null!;
    private FungibleCreationService _service = null!;
    private ReserveFungibleTokenMinter _minter = null!;

    public async Task InitializeAsync()
    {
        await SurrealTestSchema.BootstrapAsync(_namespace, "user", "holon", "wallet", "consent_grant", "fungible_creation_operation", "fungible_creation_authorization",
            "fungible_creation_projection", "fungible_asset_authority", "platform_token", "platform_genesis_discard", "platform_reserve_ledger", "native_preparation",
            "admin_bootstrap_state", "node_governance_parameters", "node_governance_policy_lock");
        _connection = new SurrealDbNetConnection(new SurrealConnectionOptions { Endpoint = SurrealTestDefaults.Endpoint,
            Namespace = _namespace, Database = "test", User = SurrealTestDefaults.User, Password = SurrealTestDefaults.Password });
        _executor = new DefaultSurrealExecutor(_connection);
        _store = new(_executor);
        _tokens = new(_executor);
        _custodyScope = new ServiceCollection().AddSingleton<INativePreparationStore>(new SurrealNativePreparationStore(_executor)).BuildServiceProvider();
        var custody = new Mock<IKeyCustodyService>(MockBehavior.Strict);
        custody.Setup(service => service.WithPlatformSigningKeyAsync(true, It.IsAny<SigningContext>(), It.IsAny<Func<byte[], Task<AZOAResult<byte[]>>>>()))
            .Returns(async (bool _, SigningContext _, Func<byte[], Task<AZOAResult<byte[]>>> sign) => AZOAResult<AZOAResult<byte[]>>.Success(await sign(_reserve.KeyPair.ClearTextPrivateKey)));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Blockchain:DefaultNetwork"] = "devnet", ["Blockchain:Chains:0:ChainType"] = "Algorand",
            ["Blockchain:Chains:0:Devnet:IsEnabled"] = "true", ["Blockchain:Chains:0:Devnet:NodeUrl"] = "http://algod.test/",
            ["Blockchain:Chains:0:Devnet:IndexerUrl"] = "http://indexer.test/", [KeyCustodyService.PlatformMnemonicConfigPath] = _reserve.ToMnemonic(),
        }).Build();
        var algorand = new AlgorandProvider(config, NullLogger<AlgorandProvider>.Instance, new TransactionSignerFactory([new AlgorandTransactionSigner()]),
            keyService: null, custodyService: custody.Object, custodyScopeFactory: _custodyScope.GetRequiredService<IServiceScopeFactory>(), httpMessageHandler: _chain);
        var providers = new Mock<IBlockchainProviderFactory>();
        providers.Setup(value => value.GetProvider("Algorand", ChainNetwork.Devnet)).Returns(algorand);
        providers.SetupGet(value => value.DefaultNetwork).Returns(ChainNetwork.Devnet);
        _service = new(_store, providers.Object, Mock.Of<IValueAccessService>(MockBehavior.Strict), NodeGovernanceGuard.Unrestricted, _executor,
            new SigningAdmissionAuthorityFactory(new SurrealUserStore(_executor), new SurrealWalletStore(_executor), _executor));
        var reserve = new Mock<IPlatformReserve>();
        reserve.Setup(value => value.GetAccountAsync("Algorand", It.IsAny<CancellationToken>()))
            .ReturnsAsync(AZOAResult<ReserveAccount>.Success(new ReserveAccount("Algorand", _reserve.Address.EncodeAsString(), true)));
        _minter = new(_service, _tokens, providers.Object, reserve.Object);
        await Execute(SurrealWriter.Create(new UserRow { Id = _operator.ToString("N"), Username = "node-operator", IsActive = true, CreatedDate = DateTimeOffset.UtcNow,
            Email = Guid.NewGuid().ToString("N") + "@example.test", PasswordHash = "fixture-no-login" }));
        await Execute(SurrealWriter.Create(new AdminBootstrapState { Id = "local", UserId = $"user:{_operator:N}", CredentialRevision = 1, SessionRevision = 1, ActivatedAt = DateTimeOffset.UtcNow }));
    }

    public async Task DisposeAsync()
    {
        try { await SurrealTestSchema.DropAsync(_namespace); }
        finally { _connection?.Dispose(); _custodyScope?.Dispose(); _chain.Dispose(); }
    }

    [Fact]
    public async Task DiscardThenClaimThenPreviewThenOneConfirmCompletesWithTheLeaseOnTheWireAndTheFeeUnderTheCap()
    {
        var wrong = await ClaimAsync("2000000000");
        (await _service.DiscardGenesisAsync(wrong, new((await _store.GetAsync(wrong))!.Version, "Wrong total; the owner chose 10^15 base units.", true), Credential(1)))
            .IsError.Should().BeFalse();
        var id = await ClaimAsync(Total);

        var preview = (await _service.PreviewGenesisAsync(id, _operator)).Result!;
        (preview.WouldSucceed, preview.Asset.TotalBaseUnits, preview.NetworkFeeBaseUnits).Should().Be((true, Total, "1000"));
        _chain.Submissions.Should().BeEmpty("preview never writes or sends");

        var result = await _service.ConfirmGenesisAsync(id, Confirm(id, Guid.NewGuid()), Credential(1));

        result.IsError.Should().BeFalse(result.Message);
        result.Result!.State.Should().Be("Completed");
        result.Result.AssetId.Should().Be(FakeChain.AssetIndex.ToString());
        var wire = (AssetCreateTransaction)Encoder.DecodeFromMsgPack<SignedTransaction>(_chain.Submissions.Single()).Tx;
        wire.Lease.Should().Equal(GenesisLease);
        wire.Fee.Should().BeLessThanOrEqualTo(1000UL);
        wire.AssetParams.Total.Should().Be(ulong.Parse(Total));
        (await _executor.QueryAsync<PlatformReserveLedger>(SurrealQuery<PlatformReserveLedger>.From())).Single().TotalSupply.Should().Be(Total);
    }

    [Fact]
    public async Task ReplayingTheSameRequestReturnsTheCompletedOperationWithoutASecondSubmission()
    {
        var id = await ClaimAsync(Total);
        var request = Confirm(id, Guid.NewGuid());
        (await _service.ConfirmGenesisAsync(id, request, Credential(1))).Result!.State.Should().Be("Completed");
        var completed = (await _store.GetAsync(id))!;

        var replay = await _service.ConfirmGenesisAsync(id, request, Credential(1));

        (replay.Result!.State, replay.Result.Version).Should().Be(("Completed", completed.Version));
        _chain.Submissions.Should().ContainSingle();
    }

    public static TheoryData<string, string, int, string> StartRefusals => new()
    {
        { "retyped total differs", "100000000000000", 1, GenesisConfirmCodes.DefinitionMismatch },
        { "other network", Total, 1, GenesisConfirmCodes.DefinitionMismatch },
        { "operator session older than the confirm window", Total, 9, GenesisConfirmCodes.StaleOperatorSession },
    };

    [Theory]
    [MemberData(nameof(StartRefusals))]
    public async Task RefusalsAtTheStartLeaveTheOperationUntouchedAndSendNothing(string scenario, string total, int sessionAgeMinutes, string code)
    {
        var id = await ClaimAsync(Total);
        var before = (await _store.GetAsync(id))!;
        var request = Confirm(id, Guid.NewGuid()) with { ExpectedTotalBaseUnits = total, ExpectedNetwork = scenario == "other network" ? "Mainnet" : "Devnet" };

        var result = await _service.ConfirmGenesisAsync(id, request, Credential(sessionAgeMinutes));

        result.Code.Should().Be(code);
        var after = (await _store.GetAsync(id))!;
        (after.State, after.Version).Should().Be((before.State, before.Version));
        _chain.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task ACreationAlreadyOnChainUnderTheReplayKeyIsRecordedAndCompletedWithoutSigningOrSubmitting()
    {
        var id = await ClaimAsync(Total);
        _chain.CreatorHistory = [_chain.HistoryReceipt(GenesisLease, _reserve.Address.EncodeAsString(), Total)];

        var result = await _service.ConfirmGenesisAsync(id, Confirm(id, Guid.NewGuid()), Credential(1));

        result.IsError.Should().BeFalse(result.Message);
        (result.Result!.State, result.Result.AssetId).Should().Be(("Completed", FakeChain.FoundAssetIndex.ToString()));
        _chain.Submissions.Should().BeEmpty();
        (await _executor.QueryAsync<NativePreparation>(SurrealQuery<NativePreparation>.From())).Should().BeEmpty("nothing was signed");
    }

    [Fact]
    public async Task APriorAttemptStillInsideItsValidityWindowRefusesAsLookupPending()
    {
        var id = await ClaimAsync(Total);
        await SeedPriorAttemptAsync(id, validUntil: _chain.Round + 500);
        var before = (await _store.GetAsync(id))!;

        var result = await _service.ConfirmGenesisAsync(id, Confirm(id, Guid.NewGuid()), Credential(1));

        result.Code.Should().Be(GenesisConfirmCodes.LookupPending);
        (await _store.GetAsync(id))!.Version.Should().Be(before.Version);
        _chain.Submissions.Should().BeEmpty();
    }

    [Fact]
    public async Task ALegacyClaimWithoutAReplayKeyCannotBeConfirmedOrPreparedThroughTheOldPath()
    {
        var id = await SeedLegacyOperationAsync();

        (await _service.ConfirmGenesisAsync(id, Confirm(id, Guid.NewGuid()), Credential(1))).Code.Should().Be(GenesisConfirmCodes.ReplayGuardMissing);
        var continued = await _service.ContinueAsync(id, _operator, null, default, Credential(1), new FungibleContinuationRequest(Guid.NewGuid(), (await _store.GetAsync(id))!.Version));

        continued.Result!.Detail.Should().Contain("replay key");
        (await _store.GetAsync(id))!.PreparedJson.Should().BeNull();
        (await _executor.QueryAsync<NativePreparation>(SurrealQuery<NativePreparation>.From())).Should().BeEmpty();
        _chain.Submissions.Should().BeEmpty();
    }

    private FungibleGenesisConfirmRequest Confirm(string id, Guid requestId) => new(_store.GetAsync(id).GetAwaiter().GetResult()!.Version, requestId, true, Total, "Devnet");

    private static byte[] GenesisLease => Convert.FromHexString(FungibleCreationIdentity.GenesisReplayKeyHex("Algorand", ChainNetwork.Devnet, PlatformToken.RecordIdFor("Algorand", "Devnet")));

    /// <summary>Claims the definition and admits it through the production intent builder; returns the operation id.</summary>
    private async Task<string> ClaimAsync(string total)
    {
        var key = "genesis-" + total;
        var claim = await _tokens.ClaimIfAbsentAsync(new PlatformToken { Id = PlatformToken.RecordIdFor("Algorand", "Devnet"), Chain = "Algorand", Network = "Devnet",
            Name = "Arda", UnitName = "ARDA", Decimals = 2, TotalSupply = total, ReserveAddress = _reserve.Address.EncodeAsString(), GenesisOperationKey = key,
            GenesisUserId = _operator.ToString("N"), ClaimedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }, default, Credential(1));
        claim.IsError.Should().BeFalse(claim.Message);
        var minted = await _minter.MintIntoReserveAsync(_operator, new FungibleTokenCreateRequest { Name = "Arda", UnitName = "ARDA", ChainType = "Algorand",
            Network = ChainNetwork.Devnet, Total = ulong.Parse(total), Decimals = 2, AuthenticationWitness = Credential(1) }, key);
        minted.IsError.Should().BeFalse(minted.Message);
        minted.Result!.Operation!.State.Should().Be("AwaitingConsent");
        return minted.Result.Operation.OperationId;
    }

    private async Task SeedPriorAttemptAsync(string id, ulong validUntil)
    {
        var row = (await _store.GetAsync(id))!;
        var intent = JsonSerializer.Deserialize<FungibleCreationIntent>(row.IntentJson)!;
        var prior = new PreparedFungibleCreation("prior", "PRIORTX", "c2lnbmVk", "algorand:" + Convert.ToBase64String(new byte[32]), intent,
            validUntil.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var history = JsonSerializer.Serialize(new[] { new FungibleCreationGeneration(0, row.IntentJson, JsonSerializer.Serialize(prior), "{}", null, null) });
        await Execute(SurrealWriter.UpdateOnly<FungibleCreationOperation>(id).Where(value => value.Version == row.Version).Set(value => value.HistoryJson, history).Build());
    }

    private async Task<string> SeedLegacyOperationAsync()
    {
        const string key = "legacy-genesis";
        var id = FungibleCreationIdentity.OperationId(_operator, null, key);
        var address = _reserve.Address.EncodeAsString();
        var intent = new FungibleCreationIntent(id, 0, _operator, null, "Algorand", ChainNetwork.Devnet, address,
            SigningContext.PlatformFor("Algorand") with { Scope = AzoaScopes.TokenCreateSign }, "Arda", "ARDA", Total, 2, false, address, address, address, address);
        var quote = new FungibleCreationQuote("", FungibleCreationIdentity.IntentHash(intent), "algorand:" + Convert.ToBase64String(new byte[32]), "1000", "100000",
            "ALGO", 6, address, DateTimeOffset.UtcNow.AddMinutes(10));
        intent = intent with { Quote = quote with { QuoteId = FungibleCreationIdentity.QuoteId(quote) } };
        var definitionId = PlatformToken.RecordIdFor("Algorand", "Devnet");
        var purpose = new PlatformGenesisAuthority(1, Credential(1), definitionId, key, PlatformGenesisIdentity.DefinitionHash(intent with { Quote = null }, key), quote.ProtocolIdentity);
        var command = new FungibleCreationCommand(_operator, null, key, Guid.Empty, address, false, "PlatformReserve", null, intent with { Quote = null }, GenesisAuthority: purpose);
        await Execute(SurrealWriter.Create(new PlatformToken { Id = definitionId, Chain = "Algorand", Network = "Devnet", Name = "Arda", UnitName = "ARDA", Decimals = 2,
            TotalSupply = Total, ReserveAddress = address, GenesisOperationKey = key, GenesisUserId = $"user:{_operator:N}", CreationOperationId = id,
            ClaimedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }));
        await Execute(SurrealWriter.Create(new FungibleCreationOperation { Id = id, ActorUserId = _operator.ToString("N"), RequestHash = CanonicalJson.Hash(command),
            RequestJson = JsonSerializer.Serialize(command), IntentJson = JsonSerializer.Serialize(intent), State = "Admitted",
            QuoteExpiresAt = quote.ExpiresAt, AcceptedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }));
        return id;
    }

    private SigningCredentialWitness Credential(int ageMinutes) => new(1, "Jwt", _operator, null, null, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(ageMinutes),
        DateTimeOffset.UtcNow.AddMinutes(20), null, null, [], false, TokenUse: AzoaClaims.TokenUseNodeOperator, OperatorCredentialRevision: 1, OperatorSessionRevision: 1);

    private async Task Execute(SurrealQuery query) => (await _executor.ExecuteAsync(query)).EnsureAllOk();

    /// <summary>algod + indexer at the HTTP edge: submissions confirm on the next round; the creator history scan is configurable.</summary>
    private sealed class FakeChain : HttpMessageHandler
    {
        public const ulong AssetIndex = 7_000_001;
        public const ulong FoundAssetIndex = 7_000_002;
        public ulong Round = 100;
        public readonly List<byte[]> Submissions = [];
        public object[] CreatorHistory = [];
        private AssetCreateTransaction? _submitted;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            if (request.Method == HttpMethod.Post && path == "/v2/transactions/simulate")
                return Reply(new Dictionary<string, object?> { ["version"] = 2, ["last-round"] = Round, ["txn-groups"] = new[] { new Dictionary<string, object?>() } });
            if (request.Method == HttpMethod.Post && path == "/v2/transactions")
            {
                var wire = await request.Content!.ReadAsByteArrayAsync(ct);
                Submissions.Add(wire);
                _submitted = (AssetCreateTransaction)Encoder.DecodeFromMsgPack<SignedTransaction>(wire).Tx;
                return Reply(new { txId = _submitted.TxID() });
            }
            if (path == "/v2/transactions/params") return Reply(new Dictionary<string, object>
            {
                ["fee"] = 0, ["min-fee"] = 1000, ["last-round"] = Round, ["genesis-id"] = "local-v1",
                ["genesis-hash"] = Convert.ToBase64String(new byte[32]), ["consensus-version"] = "test",
            });
            if (path.StartsWith("/v2/blocks/", StringComparison.Ordinal))
                return Reply(new Dictionary<string, object> { ["genesis-hash"] = Convert.ToBase64String(new byte[32]) });
            if (query.Contains("address=", StringComparison.Ordinal))
                return Reply(new Dictionary<string, object?> { ["current-round"] = Round, ["transactions"] = CreatorHistory });
            return Reply(new Dictionary<string, object?> { ["current-round"] = Round + 10,
                ["transactions"] = _submitted is null ? Array.Empty<object>() : [Receipt(_submitted)] });
        }

        /// <summary>An indexed acfg that created the platform asset under the given lease (as if a prior attempt had landed).</summary>
        public Dictionary<string, object> HistoryReceipt(byte[] lease, string creator, string total) => new()
        {
            ["id"] = "FOUNDTX", ["tx-type"] = "acfg", ["sender"] = creator, ["lease"] = Convert.ToBase64String(lease),
            ["confirmed-round"] = Round - 50, ["created-asset-index"] = FoundAssetIndex, ["asset-config-transaction"] = AssetConfig(creator, ulong.Parse(total)),
        };

        private static Dictionary<string, object> Receipt(AssetCreateTransaction tx) => new()
        {
            ["id"] = tx.TxID(), ["tx-type"] = "acfg", ["sender"] = tx.Sender.EncodeAsString(), ["fee"] = tx.Fee!.Value,
            ["first-valid"] = tx.FirstValid!.Value, ["last-valid"] = tx.LastValid!.Value, ["note"] = Convert.ToBase64String(tx.Note),
            ["confirmed-round"] = tx.FirstValid.Value + 1, ["created-asset-index"] = AssetIndex,
            ["asset-config-transaction"] = AssetConfig(tx.Sender.EncodeAsString(), tx.AssetParams.Total!.Value),
        };

        private static Dictionary<string, object> AssetConfig(string creator, ulong total) => new()
        {
            ["asset-id"] = 0, ["params"] = new Dictionary<string, object>
            {
                ["creator"] = creator, ["total"] = total, ["decimals"] = 2, ["name"] = "Arda", ["unit-name"] = "ARDA",
                ["manager"] = creator, ["reserve"] = creator, ["freeze"] = creator, ["clawback"] = creator,
            },
        };

        private static HttpResponseMessage Reply(object payload) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload)) };
    }
}
